using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>DS §6.1 steps 3-4 / FS §5.4 steps 5-6, shared by the single-shot pipeline
/// (<see cref="UploadService"/>) and resumable sessions (<see cref="UploadSessionService"/>): ask the
/// placement engine for candidates, then reserve and prepare each in turn until one succeeds.
///
/// <para>A candidate that cannot take the reservation (it filled up since the decision), or whose prepare or
/// pre-flight fails with a quota / availability / rate-limit error, is released, recorded (health, plus a
/// capacity shrink on quota) and skipped; when every candidate fails the caller gets an
/// <see cref="InsufficientStorageException"/> whose <c>rejected</c> list merges the engine's reasons with
/// these. Falling back here is free because prepare happens before any of the body is read — DS §6.1 forbids
/// falling back once streaming has started.</para>
///
/// <para>An upload whose size is unknown (FS §5.5) reserves nothing: the placement engine has already skipped
/// the free-space filter for it, so the first candidate is taken as-is and the partition's
/// <c>reserved_bytes</c> is never touched.</para></summary>
public sealed class UploadPreparer(
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    PlacementService placement,
    ReservationService reservations,
    HealthCheckTrigger healthTrigger,
    IClock clock,
    ILogger<UploadPreparer> log)
{
    /// <summary>FS §5.4 step 4a's rejection wording, verbatim: a candidate whose adapter set
    /// <see cref="AdapterCapabilities.RequiresUploadLength"/> while the upload's size is unknown.</summary>
    public const string LengthRequiredReason = "provider requires a declared upload size";

    public async Task<Prepared> PrepareAsync(PrepareRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var decision = await placement
            .ChooseAsync(request.Path, request.Size, request.PartitionOverride, null, ct)
            .ConfigureAwait(false);

        var rejected = PlacementService.RejectionDetails(decision.Result.Rejected);

        foreach (var candidate in decision.Candidates)
        {
            Reservation? reservation = null;

            if (request.Size is { } size)
            {
                reservation = await reservations
                    .TryReserveAsync(candidate, size, request.OwnerKind, request.OwnerId, ct)
                    .ConfigureAwait(false);

                if (reservation is null)
                {
                    rejected.Add(PlacementService.Rejection(candidate.Name, "reservation lost race"));
                    continue;
                }
            }

            try
            {
                return await PrepareOneAsync(candidate, reservation, request, ct).ConfigureAwait(false);
            }
            catch (LengthRequiredException)
            {
                // Not a StorageException at all — the provider was never asked anything, so there is nothing
                // to record on the partition beyond the placement rejection itself (FS §5.4 step 4a).
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                rejected.Add(PlacementService.Rejection(candidate.Name, LengthRequiredReason));
            }
            catch (StorageException ex) when (ex is StorageQuotaExceededException or StorageUnavailableException or StorageRateLimitedException)
            {
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                await RecordFailureAsync(candidate, ex, ct).ConfigureAwait(false);
                rejected.Add(PlacementService.Rejection(candidate.Name, $"prepare failed: {ex.Message}"));
            }
            catch (StorageAuthException ex)
            {
                // NOT a fallback candidate (FS §5.4 lists capacity and availability only) — a credential
                // problem is the operator's to fix, and silently writing the file somewhere else would hide
                // it. It still gets the full bookkeeping, though: unhealthy + auth_failure + an out-of-band
                // health check, which is what trips the breaker to Unreachable.
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                await RecordFailureAsync(candidate, ex, ct).ConfigureAwait(false);
                throw;
            }
            catch
            {
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                throw;
            }
        }

        throw new InsufficientStorageException("No partition accepted the upload.")
        {
            Details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["rejected"] = rejected },
        };
    }

    /// <summary>Partition bookkeeping for a provider failure anywhere on the upload path (FS §5.4 step 6, and
    /// the commit seam's <c>MoveAsync</c>): the partition is marked unhealthy so health/placement stop
    /// favouring it; a quota failure additionally records a capacity shrink at what is already used, so
    /// placement stops offering space the provider denies (the next successful health check lifts it); and an
    /// auth failure additionally sets <c>auth_failure</c>, which is what the breaker reads to open
    /// immediately.
    ///
    /// <para>Written through <see cref="IPartitionRepository.RecordHealthAsync"/>, never by writing back the
    /// candidate entity: this runs while other requests may hold reservations on the same partition, and the
    /// candidate was loaded before any of them existed.</para></summary>
    public async Task RecordFailureAsync(Partition candidate, StorageException exception, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(exception);

        try
        {
            await partitions.RecordHealthAsync(
                candidate.Id,
                ok: false,
                exception.Message,
                clock.UtcNow,
                shrinkCapacityToUsed: exception is StorageQuotaExceededException,
                authFailure: exception is StorageAuthException,
                ct).ConfigureAwait(false);
        }
        catch (Exception bookkeepingEx)
        {
            // Never let bookkeeping mask the placement outcome: the next candidate (or the final
            // InsufficientStorage) is what the caller needs.
            log.LogWarning(bookkeepingEx, "Failed to record the provider failure for partition {Partition}", candidate.Name);
        }

        // Ask the health-check service to look at this partition out of band rather than waiting for the
        // next scheduled sweep (contracts.md "Health checks") — EXCEPT on a quota failure: an immediate
        // check that then succeeds (the account is not otherwise broken) would call RecordQuotaAsync and
        // undo the capacity shrink above within seconds, defeating the whole point of shrinking it (FS §5.4
        // step 6 wants the shrink to hold until the next PERIODIC check). Availability/rate-limit/auth
        // failures have no such shrink to protect, so they still get the fast path. Request never throws
        // (the channel is unbounded), so this needs no guard of its own.
        if (exception is not StorageQuotaExceededException)
        {
            healthTrigger.Request(candidate.Id);
        }
    }

    /// <summary>Gives reserved space back on a path that is already failing. Uses
    /// <see cref="CancellationToken.None"/> — a client that disconnected mid-upload is exactly when the
    /// reservation most needs releasing — and never throws: startup reconciliation is the backstop. A null
    /// reservation (unknown-size upload) is a no-op.</summary>
    public async Task ReleaseBestEffortAsync(Reservation? reservation)
    {
        if (reservation is null)
        {
            return;
        }

        try
        {
            await reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to release the space reservation on partition {Partition}", reservation.PartitionId);
        }
    }

    /// <summary>The prepare step for one candidate (DS §6.1 step 4): build its adapter, run the two
    /// capability-driven guards (declared-size, case-insensitive sibling), create the destination folder, pick
    /// the temp name the bytes will be written to, then run the caller's pre-flight (providers with a real one
    /// — Drive/OneDrive/resumable sessions — open it here, so a quota rejection can still fall back to the
    /// next candidate).</summary>
    private async Task<Prepared> PrepareOneAsync(Partition candidate, Reservation? reservation, PrepareRequest request, CancellationToken ct)
    {
        var adapter = await adapters.GetAsync(candidate, ct).ConfigureAwait(false);

        if (request.Size is null && adapter.Capabilities.HasFlag(AdapterCapabilities.RequiresUploadLength))
        {
            throw new LengthRequiredException();
        }

        if (!adapter.Capabilities.HasFlag(AdapterCapabilities.CaseSensitive))
        {
            await GuardAgainstCaseOnlySiblingAsync(adapter, candidate, request.Path, ct).ConfigureAwait(false);
        }

        var parentProviderPath = request.Path.Parent.ToProviderPath();
        await adapter.EnsureFolderAsync(parentProviderPath, ct).ConfigureAwait(false);

        var tempPath = parentProviderPath.Combine(Uploads.UploadNames.NewTempName(request.Path.Name));
        var prepared = new Prepared(candidate, adapter, tempPath, reservation);

        if (request.Preflight is null)
        {
            return prepared;
        }

        var preflightResult = await request.Preflight(prepared, ct).ConfigureAwait(false);
        return prepared with { PreflightResult = preflightResult };
    }

    /// <summary>DS §7.5 / ADR-0025: a provider that does not report <see cref="AdapterCapabilities.CaseSensitive"/>
    /// treats two names differing only by case as one object, even though ps-ps' own tree keeps them apart.
    /// Stats EVERY segment of the destination below the partition root, from the volume down to the leaf —
    /// each of which such a provider matches regardless of case (DS §5: the <see cref="ObjectInfo.Path"/> it
    /// returns carries the provider's OWN spelling of the leaf segment asked about) — and throws when one comes
    /// back spelled differently (compared ordinally, both in NFC). Comparing only the leaf would let
    /// <c>/vol/Docs/new.txt</c> land inside an existing <c>vol/docs</c>, silently merging two of ps-ps'
    /// folders. The walk stops at the first segment the provider does not hold: nothing can exist below it. An
    /// exact-case match is an ordinary overwrite, not a conflict, and is let through. Runs before the parent
    /// folder is even created, so a rejected upload leaves no trace at the provider; a
    /// <see cref="StorageException"/> raised by a stat itself is not caught here and takes the normal
    /// prepare-failure path (fallback, or an immediate failure) instead of becoming a conflict.</summary>
    private static async Task GuardAgainstCaseOnlySiblingAsync(IStorageAdapter adapter, Partition candidate, VirtualPath path, CancellationToken ct)
    {
        var level = ProviderPath.Root;
        foreach (var segment in path.Segments)
        {
            level = level.Combine(segment);

            var existing = await adapter.StatAsync(level, ct).ConfigureAwait(false);
            if (existing is null)
            {
                return;
            }

            if (!string.Equals(Nfc.Of(existing.Path.Name), segment, StringComparison.Ordinal))
            {
                throw new ConflictException(
                    $"'{path}' differs from the existing '{existing.Path.Name}' on partition '{candidate.Name}' only by case, and that partition's provider is case-insensitive.");
            }
        }
    }

    /// <summary>Signals from <see cref="PrepareOneAsync"/> that this candidate's adapter needs the upload's
    /// total length declared up front and <see cref="PrepareRequest.Size"/> does not have one (FS §5.4 step
    /// 4a). Never a <see cref="StorageException"/> — the provider was never asked anything — so it is caught
    /// by name in <see cref="PrepareAsync"/>'s loop rather than falling into the quota/availability handling,
    /// and turned into an ordinary rejection: the candidate is skipped exactly like one the free-space filter
    /// already removed.</summary>
    private sealed class LengthRequiredException : Exception;
}

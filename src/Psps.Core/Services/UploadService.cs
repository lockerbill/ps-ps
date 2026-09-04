using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Streams;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Single-shot upload pipeline (DS §6.1). Resumable/multipart uploads and same-content dedup
/// arrive in M3; this implementation always writes to a temp object then moves it into place.</summary>
public sealed class UploadService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    NamespaceService namespaceService,
    PlacementService placement,
    ReservationService reservations,
    HealthCheckTrigger healthTrigger,
    ILogger<UploadService> log)
{
    public async Task<PutOutcome> PutAsync(PutRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path;
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        var parentPath = path.Parent;
        var parentNode = await namespaceService.EnsureFolderAsync(parentPath, ct).ConfigureAwait(false);

        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (request.FailIfExists)
            {
                throw new PreconditionFailedException($"'{path}' already exists.");
            }

            if (existing.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is a folder.");
            }
        }

        // DS §6.1 steps 3-4 / FS §5.4: candidates from the placement engine, then RESERVE and PREPARE each in
        // turn until one succeeds. Nothing of the body is read until a prepare has succeeded, and there is no
        // fallback afterwards. A single-shot upload always knows its length (FS §5.5), so it always reserves.
        var decision = await placement.ChooseAsync(path, request.Length, request.PartitionOverride, null, ct).ConfigureAwait(false);
        var prepared = await PrepareFirstUsableAsync(decision, parentPath, path.Name, request.Length, ct).ConfigureAwait(false);

        try
        {
            return await StreamAndCommitAsync(request, parentNode, existing, prepared, ct).ConfigureAwait(false);
        }
        catch
        {
            // Belt and braces for every failure path below: the success path already released the
            // reservation inside the commit transaction, and releasing twice is a no-op.
            await ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>DS §6.1 steps 5-8 on the partition <see cref="PrepareFirstUsableAsync"/> settled on: stream
    /// the body to the temp object (hashing on the way), move it into place, then commit the index in one
    /// transaction that also releases the reservation and adds the size to <c>used_bytes</c>.</summary>
    private async Task<PutOutcome> StreamAndCommitAsync(PutRequest request, Node parentNode, Node? existing, Prepared prepared, CancellationToken ct)
    {
        var path = request.Path;
        var partition = prepared.Partition;
        var adapter = prepared.Adapter;
        var tempPath = prepared.TempPath;
        var options = new PutOptions(request.ContentType, request.Mtime, ExpectedSha256: request.ExpectedSha256);

        // Order matters: hashing sits inside length-enforcement, so the recorded hash covers exactly the
        // bytes accepted (never bytes beyond a declared-but-wrong Content-Length).
        await using var hashing = new HashingStream(request.Content);
        await using var lengthEnforced = new LengthEnforcingStream(hashing, request.Length);

        PutResult putResult;
        try
        {
            putResult = await adapter.PutAsync(tempPath, lengthEnforced, request.Length, options, ct).ConfigureAwait(false);
        }
        catch (LengthMismatchException)
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ValidationException("Request body length does not match Content-Length.");
        }
        catch (StorageQuotaExceededException ex)
        {
            // FS §5.4 step 6: fallback is only possible before the body is consumed — a client stream cannot
            // be rewound — so the partition gets exactly the bookkeeping a failed prepare would have given it
            // (a capacity shrink recorded, marked unhealthy) and the client gets a 507 and retries, by which
            // time placement will skip this partition.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            await ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            await RecordPartitionFailureAsync(partition, ex, ct).ConfigureAwait(false);

            throw new InsufficientStorageException($"Partition '{partition.Name}' rejected the upload: {ex.Message}")
            {
                Details = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["rejected"] = new List<object?> { PlacementService.Rejection(partition.Name, ex.Message) },
                },
            };
        }
        catch (StorageException ex) when (ex is StorageUnavailableException or StorageRateLimitedException)
        {
            // Same bookkeeping, but the provider is unavailable rather than full: the HTTP layer maps this to
            // 503 ProviderError (retryable).
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            await ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            await RecordPartitionFailureAsync(partition, ex, ct).ConfigureAwait(false);
            throw;
        }
        catch (StorageAuthException ex)
        {
            // Credentials, not capacity: FS §5.4 makes only capacity and availability failures fallback
            // candidates, so this propagates either way — but the partition must still be marked unhealthy
            // and flagged auth_failure, or the very next request would pick it again and the breaker would
            // never learn (contracts.md "Health checks"). RecordPartitionFailureAsync also asks for an
            // out-of-band check, which is what actually moves it to Unreachable.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            await ReleaseBestEffortAsync(prepared.Reservation).ConfigureAwait(false);
            await RecordPartitionFailureAsync(partition, ex, ct).ConfigureAwait(false);
            throw;
        }
        catch
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        if (request.ExpectedSha256 is not null &&
            !string.Equals(request.ExpectedSha256, hashing.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ChecksumMismatchException(
                $"Expected SHA-256 '{request.ExpectedSha256}' but the uploaded content hashed to '{hashing.Sha256Hex}'.");
        }

        Blob? oldBlob = null;
        Partition? oldPartition = null;
        if (existing?.BlobId is not null)
        {
            oldBlob = await blobs.GetByIdAsync(existing.BlobId, ct).ConfigureAwait(false);
            if (oldBlob is not null)
            {
                oldPartition = await partitions.GetByIdAsync(oldBlob.PartitionId, ct).ConfigureAwait(false);
            }
        }

        ProviderRef movedRef;
        try
        {
            movedRef = await adapter.MoveAsync(putResult.Ref, path.ToProviderPath(), ct).ConfigureAwait(false);
        }
        catch
        {
            // The move never completed, so the content is still (or never was) at the temp path.
            await TempObjectCleanup.DeleteBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        var now = clock.UtcNow;
        var nodeId = existing?.Id ?? Id.New(Id.Node);
        var newBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = hashing.Sha256Hex,
            Md5 = hashing.Md5Hex,
            Size = putResult.Size,
            ETag = $"\"{hashing.Md5Hex}\"",
            // Verbatim from the adapter (ADR-0016) — never inferred from which hash fields are populated.
            ProviderHashKind = putResult.ProviderHashKind,
            ProviderHash = putResult.ProviderHash,
            PartitionId = partition.Id,
            ProviderRef = movedRef.Json,
            HolderNodeId = nodeId,
            RefCount = 1,
            CreatedAt = now,
        };

        Node? createdNode = null;

        try
        {
            await uow.RunInTransactionAsync(
                async innerCt =>
                {
                    // FK-safe write order (nodes.blob_id -> blobs.id and blobs.holder_node_id -> nodes.id are
                    // both non-deferrable RESTRICT FKs): the node must exist with BlobId = null before the new
                    // blob can name it as holder, and only then can the node's BlobId be pointed at the blob.
                    if (existing is not null)
                    {
                        if (existing.BlobId is not null)
                        {
                            existing.BlobId = null;
                            await nodes.UpdateAsync(existing, innerCt).ConfigureAwait(false);
                        }
                    }
                    else
                    {
                        createdNode = new Node
                        {
                            Id = nodeId,
                            ParentId = parentNode.Id,
                            Name = path.Name,
                            Kind = NodeKind.File,
                            Path = path.Value,
                            State = NodeState.Live,
                            Size = putResult.Size,
                            ContentType = request.ContentType ?? "application/octet-stream",
                            Mtime = request.Mtime ?? now,
                            CreatedAt = now,
                            UpdatedAt = now,
                            BlobId = null,
                            IsCanonical = true,
                        };
                        await nodes.AddAsync(createdNode, innerCt).ConfigureAwait(false);
                    }

                    await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);

                    if (oldBlob is not null)
                    {
                        await blobs.DeleteAsync(oldBlob.Id, innerCt).ConfigureAwait(false);
                        if (oldPartition is not null)
                        {
                            await partitions.AdjustUsedBytesAsync(oldPartition.Id, -oldBlob.Size, innerCt).ConfigureAwait(false);
                        }
                    }

                    var holderNode = existing ?? createdNode!;
                    holderNode.Size = putResult.Size;
                    holderNode.ContentType = request.ContentType ?? "application/octet-stream";
                    holderNode.Mtime = request.Mtime ?? now;
                    holderNode.BlobId = newBlob.Id;
                    holderNode.IsCanonical = true;
                    holderNode.UpdatedAt = now;
                    await nodes.UpdateAsync(holderNode, innerCt).ConfigureAwait(false);

                    await partitions.AdjustUsedBytesAsync(partition.Id, putResult.Size, innerCt).ConfigureAwait(false);

                    // FS §5.4 step 7: the reservation goes away in the same transaction that turns the space
                    // it was holding into used_bytes, so the partition's free space never dips or jumps
                    // between the two writes.
                    await reservations.ReleaseAsync(prepared.Reservation, innerCt).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The content already moved into place at `path`'s provider location before the index commit
            // failed. A brand-new file has no index row at all yet, so the object is a safe-to-delete orphan;
            // an overwrite's object now holds the NEW bytes at what the (rolled-back) index still thinks is
            // the OLD blob's location — deleting it would destroy data with no compensating benefit, so it
            // is left in place and logged loudly instead (there is no automated reconciliation for this yet;
            // a later milestone's integrity scrub is the eventual fix, not anything running today).
            if (existing is null)
            {
                try
                {
                    await adapter.DeleteAsync(movedRef, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception cleanupEx)
                {
                    log.LogWarning(cleanupEx, "Failed to clean up the orphaned object at {Path} after a failed upload commit", path);
                }
            }
            else
            {
                log.LogError(ex, "Upload to {Path} moved new content into place but the index commit failed; object and index are inconsistent and need manual reconciliation", path);
            }

            throw;
        }

        // Only now that the index commit succeeded do we touch the old object's provider. Same-partition
        // overwrites never get here (IStorageAdapter.MoveAsync above already replaced it atomically) — this
        // only fires for a cross-partition overwrite (PartitionOverride pointing somewhere new), where the
        // move only ever touched the destination partition and nothing else would ever clean up the old
        // object. Doing this before the commit would risk losing the old content if the move or the commit
        // then failed, while the rolled-back index still pointed at it.
        if (oldBlob is not null && oldPartition is not null && !string.Equals(oldPartition.Id, partition.Id, StringComparison.Ordinal))
        {
            try
            {
                var oldAdapter = await adapters.GetAsync(oldPartition, ct).ConfigureAwait(false);
                await oldAdapter.DeleteAsync(new ProviderRef(oldBlob.ProviderRef), ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Best effort: the new content is already committed; a stray object on another partition is
                // a problem for a later milestone's integrity scrub to catch, not a reason to fail an
                // otherwise-successful upload.
                log.LogWarning(ex, "Failed to delete the old object on partition {Partition} during a cross-partition overwrite of {Path}", oldPartition.Name, path);
            }
        }

        var finalNode = existing ?? createdNode!;
        var nodeInfo = new NodeInfo(finalNode, newBlob, partition);
        return new PutOutcome(nodeInfo, Created: existing is null);
    }

    /// <summary>FS §5.4 step 6: reserve on each candidate in order and run its prepare step, returning the
    /// first that succeeds. A candidate that cannot take the reservation (it filled up since the decision) or
    /// whose prepare fails with a quota / availability / rate-limit error is released, recorded (health, and a
    /// capacity shrink on quota) and skipped; when every candidate fails the caller gets an
    /// <see cref="InsufficientStorageException"/> whose <c>rejected</c> list merges the engine's reasons with
    /// these. Because prepare happens before any of the body is read, falling back here costs nothing — DS
    /// §6.1 forbids falling back once streaming has started.</summary>
    private async Task<Prepared> PrepareFirstUsableAsync(
        PlacementDecision decision,
        VirtualPath parentPath,
        string name,
        long size,
        CancellationToken ct)
    {
        var rejected = PlacementService.RejectionDetails(decision.Result.Rejected);

        foreach (var candidate in decision.Candidates)
        {
            var reservation = await reservations
                .TryReserveAsync(candidate, size, ReservationService.OwnerKindRequest, null, ct)
                .ConfigureAwait(false);

            if (reservation is null)
            {
                rejected.Add(PlacementService.Rejection(candidate.Name, "reservation lost race"));
                continue;
            }

            try
            {
                return await PrepareAsync(candidate, reservation, parentPath, name, ct).ConfigureAwait(false);
            }
            catch (StorageException ex) when (ex is StorageQuotaExceededException or StorageUnavailableException or StorageRateLimitedException)
            {
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                await RecordPartitionFailureAsync(candidate, ex, ct).ConfigureAwait(false);
                rejected.Add(PlacementService.Rejection(candidate.Name, $"prepare failed: {ex.Message}"));
            }
            catch (StorageAuthException ex)
            {
                // NOT a fallback candidate (FS §5.4 lists capacity and availability only) — a credential
                // problem is the operator's to fix, and silently writing the file somewhere else would hide
                // it. It still gets the full bookkeeping, though: unhealthy + auth_failure + an out-of-band
                // health check, which is what trips the breaker to Unreachable.
                await ReleaseBestEffortAsync(reservation).ConfigureAwait(false);
                await RecordPartitionFailureAsync(candidate, ex, ct).ConfigureAwait(false);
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

    /// <summary>The prepare step for one candidate (DS §6.1 step 4): build its adapter and create the
    /// destination folder. Providers with a real pre-flight (Drive/OneDrive upload sessions) open it here
    /// too, from M3. Returns everything the streaming step needs, including the reserved temp name the body
    /// is written to and the space reservation it must eventually give back.</summary>
    private async Task<Prepared> PrepareAsync(Partition candidate, Reservation reservation, VirtualPath parent, string name, CancellationToken ct)
    {
        var adapter = await adapters.GetAsync(candidate, ct).ConfigureAwait(false);
        var parentProviderPath = parent.ToProviderPath();
        await adapter.EnsureFolderAsync(parentProviderPath, ct).ConfigureAwait(false);

        return new Prepared(candidate, adapter, parentProviderPath.Combine($".psps-upload-{Ulid.NewString()}-{name}"), reservation);
    }

    /// <summary>Partition bookkeeping for a provider failure on the upload path (FS §5.4 step 6): the
    /// partition is marked unhealthy so health/placement stop favouring it; a quota failure additionally
    /// records a capacity shrink at what is already used, so placement stops offering space the provider
    /// denies (the next successful health check lifts it); and an auth failure additionally sets
    /// <c>auth_failure</c>, which is what the breaker reads to open immediately.
    ///
    /// <para>Written through <see cref="IPartitionRepository.RecordHealthAsync"/>, never by writing back the
    /// candidate entity: this runs while other requests may hold reservations on the same partition, and the
    /// candidate was loaded before any of them existed.</para></summary>
    private async Task RecordPartitionFailureAsync(Partition candidate, StorageException ex, CancellationToken ct)
    {
        try
        {
            await partitions.RecordHealthAsync(
                candidate.Id,
                ok: false,
                ex.Message,
                clock.UtcNow,
                shrinkCapacityToUsed: ex is StorageQuotaExceededException,
                authFailure: ex is StorageAuthException,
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
        if (ex is not StorageQuotaExceededException)
        {
            healthTrigger.Request(candidate.Id);
        }
    }

    /// <summary>Gives reserved space back on a path that is already failing. Uses
    /// <see cref="CancellationToken.None"/> — a client that disconnected mid-upload is exactly when the
    /// reservation most needs releasing — and never throws: startup reconciliation is the backstop.</summary>
    private async Task ReleaseBestEffortAsync(Reservation reservation)
    {
        try
        {
            await reservations.ReleaseAsync(reservation, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to release the space reservation on partition {Partition}", reservation.PartitionId);
        }
    }

    /// <summary>One candidate's successful prepare: where the body will be streamed, through what, and the
    /// reservation held for it.</summary>
    private sealed record Prepared(Partition Partition, IStorageAdapter Adapter, ProviderPath TempPath, Reservation Reservation);
}

using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Options;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Space reservations (DS §8.1, §3.3). A reservation is the only thing that stops two concurrent
/// uploads from both being told a partition has room for them: <see cref="TryReserveAsync"/> inserts the row
/// and bumps <c>partitions.reserved_bytes</c> in one conditional statement pair, so the loser of the race
/// simply gets null back and the caller moves to the next candidate. Every reservation is released — on
/// success inside the same transaction as the <c>used_bytes</c> adjustment, on failure best-effort — and
/// anything that outlives the process is dropped by <see cref="ReconcileAtStartupAsync"/>.</summary>
public sealed class ReservationService(
    IReservationRepository reservations,
    IPartitionRepository partitions,
    IPspsSettings settings,
    IClock clock,
    ILogger<ReservationService> log)
{
    /// <summary>A single-shot request holds its reservation only for the length of that request; it has no
    /// owning row, so <see cref="Reservation.OwnerId"/> stays null (DS §3.2).</summary>
    public const string OwnerKindRequest = "request";

    /// <summary>A resumable upload session (M3): owned by an <c>uploads</c> row.</summary>
    public const string OwnerKindUpload = "upload";

    /// <summary>A migrate/rebalance job (M6): owned by a <c>jobs</c> row.</summary>
    public const string OwnerKindJob = "job";

    /// <summary>Reserves <paramref name="bytes"/> on <paramref name="p"/>, or returns null when the partition
    /// cannot take them (it filled up between the placement decision and now — FS §5.4 step 6's lost race).
    /// The caller owns the returned reservation and must release it.</summary>
    public async Task<Reservation?> TryReserveAsync(Partition p, long bytes, string ownerKind, string? ownerId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);

        var reservation = new Reservation
        {
            Id = Id.New(Id.Reservation),
            PartitionId = p.Id,
            Bytes = bytes,
            OwnerKind = ownerKind,
            OwnerId = ownerId,
            CreatedAt = clock.UtcNow,
        };

        var reserved = await reservations.TryReserveAsync(reservation, HeadroomBytesFor(p), ct).ConfigureAwait(false);
        return reserved ? reservation : null;
    }

    /// <summary>Idempotent (a reservation already gone is a no-op), and callable inside an ambient
    /// <see cref="IUnitOfWork"/> transaction so a successful upload's release commits together with its
    /// <c>used_bytes</c> increment.</summary>
    public Task ReleaseAsync(Reservation r, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);
        return reservations.ReleaseAsync(r.Id, ct);
    }

    /// <summary>DS §4.1: drop the reservations no live owner can still release, then rebuild the cached
    /// <c>reserved_bytes</c> counters from what is left. Runs once, after migrations.</summary>
    public async Task ReconcileAtStartupAsync(CancellationToken ct)
    {
        // A "request" reservation never outlives its HTTP request, so any row still here is from a process
        // that died mid-upload.
        var requestCount = await reservations.DeleteWhereAsync(OwnerKindRequest, ct).ConfigureAwait(false);

        // M3: an "upload" reservation is only dropped when its owning `uploads` row is gone (DS §3.3).
        var uploadCount = await reservations.DeleteUploadOrphansAsync(ct).ConfigureAwait(false);

        // M6: a "job" reservation belongs to a job that can still release it, so it survives exactly as long
        // as its owner is queued or running (DS §3.3). Rows owned by a finished job — or by no job at all —
        // are what a crash left behind. A job left `running` by that crash is re-queued by
        // JobDispatcher.RecoverAfterRestartAsync, so it counts as active here either way.
        var jobCount = await reservations.DeleteJobOrphansAsync(ct).ConfigureAwait(false);

        await reservations.RecomputeReservedBytesAsync(ct).ConfigureAwait(false);

        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        log.LogInformation(
            "Startup reservation reconciliation dropped {RequestReservations} request and {OwnedReservations} upload/job reservations; {ReservedBytes} bytes remain reserved across {PartitionCount} partitions (placement headroom defaults: {DefaultHeadroomBytes} bytes / {DefaultHeadroomPercent}%)",
            requestCount,
            uploadCount + jobCount,
            all.Sum(p => p.ReservedBytes),
            all.Count,
            settings.Placement.DefaultHeadroomBytes,
            settings.Placement.DefaultHeadroomPercent);
    }

    /// <summary>The headroom the reservation check subtracts (contracts.md): the larger of the partition's
    /// absolute and percentage headroom — the same value <see cref="Placement.PartitionSnapshot.FreeBytes"/>
    /// uses, so a partition placement offered is not then refused by arithmetic it never saw. Unknown
    /// capacity means unlimited, and a percentage of unlimited is meaningless, so headroom is 0. The
    /// percentage is taken off the EFFECTIVE capacity (<see cref="PartitionCapacity.EffectiveCapacityBytes(Partition)"/>),
    /// for the same reason.</summary>
    public static long HeadroomBytesFor(Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);

        return p.EffectiveCapacityBytes() is { } capacity
            ? Math.Max(p.HeadroomBytes, (long)(capacity * p.HeadroomPercent / 100))
            : 0;
    }
}

using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IReservationRepository
{
    /// <summary>Inserts the reservation and bumps <c>partitions.reserved_bytes</c> in one statement pair,
    /// only if (capacity − used − reserved − <paramref name="headroomBytes"/>) ≥ <c>r.Bytes</c>. "capacity"
    /// here is the same effective figure <see cref="Psps.Core.Domain.PartitionCapacity"/> computes — the
    /// override or the provider's reading, clamped by any recorded capacity shrink — evaluated in SQL against
    /// the CURRENT row, and only "nothing known at all" counts as unlimited. Returns false when the partition
    /// cannot take it (no row written). Runs inside `BEGIN IMMEDIATE` (joins an ambient
    /// <see cref="IUnitOfWork"/> transaction if one is open).</summary>
    Task<bool> TryReserveAsync(Reservation r, long headroomBytes, CancellationToken ct);

    /// <summary>Deletes the reservation row and decrements the owning partition's <c>reserved_bytes</c>
    /// (never below zero). Idempotent: a missing id is a no-op. Callable inside
    /// <see cref="IUnitOfWork.RunInTransactionAsync{T}"/> — joins the ambient transaction if one is open.</summary>
    Task ReleaseAsync(string reservationId, CancellationToken ct);

    Task<IReadOnlyList<Reservation>> GetAllAsync(CancellationToken ct);

    /// <summary>Deletes every reservation with the given <c>owner_kind</c> (does not adjust
    /// <c>reserved_bytes</c> — callers recompute via <see cref="RecomputeReservedBytesAsync"/>). Used by
    /// startup reconciliation (DS §4.1). Returns the number of rows deleted.</summary>
    Task<int> DeleteWhereAsync(string ownerKind, CancellationToken ct);

    /// <summary>Deletes reservations with <c>owner_kind = "upload"</c> whose <c>owner_id</c> has no matching
    /// row in <c>uploads</c> (DS §3.3: an "upload" reservation is dropped only when its owning row is gone).
    /// Does not adjust <c>reserved_bytes</c> — callers recompute via <see cref="RecomputeReservedBytesAsync"/>.
    /// Used by startup reconciliation (DS §4.1). Returns the number of rows deleted.</summary>
    Task<int> DeleteUploadOrphansAsync(CancellationToken ct);

    /// <summary>Deletes reservations with <c>owner_kind = "job"</c> whose <c>owner_id</c> is not a
    /// <c>queued</c> or <c>running</c> job (DS §3.3: a job reservation lives exactly as long as the job that
    /// can still release it). Does not adjust <c>reserved_bytes</c> — callers recompute via
    /// <see cref="RecomputeReservedBytesAsync"/>. Used by startup reconciliation (DS §4.1). Returns the
    /// number of rows deleted.</summary>
    Task<int> DeleteJobOrphansAsync(CancellationToken ct);

    /// <summary>Recomputes every partition's <c>reserved_bytes</c> as Σ reservations.bytes for that
    /// partition, in one statement.</summary>
    Task RecomputeReservedBytesAsync(CancellationToken ct);
}

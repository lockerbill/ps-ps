using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

/// <summary>DS §8.1: <see cref="TryReserveAsync"/> and <see cref="ReleaseAsync"/> run the UPDATE/INSERT (or
/// DELETE/UPDATE) pair inside `BEGIN IMMEDIATE` via <see cref="IUnitOfWork.RunInTransactionAsync{T}"/>,
/// which joins an already-open ambient transaction instead of nesting a new one — so a caller can fold a
/// release into the same transaction as e.g. `used_bytes += size` (contracts.md "Placement in the upload
/// pipeline").</summary>
internal sealed class ReservationRepository(PspsDbContext db, IUnitOfWork uow) : IReservationRepository
{
    public Task<bool> TryReserveAsync(Reservation r, long headroomBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);

        return uow.RunInTransactionAsync(
            async innerCt =>
            {
                var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                        $"""
                         UPDATE partitions
                         SET reserved_bytes = reserved_bytes + {r.Bytes}
                         WHERE id = {r.PartitionId}
                           AND (COALESCE(capacity_override_bytes, capacity_bytes, capacity_shrunk_bytes) IS NULL
                                OR MIN(COALESCE(capacity_override_bytes, capacity_bytes, 9223372036854775807),
                                       COALESCE(capacity_shrunk_bytes, 9223372036854775807))
                                   - used_bytes - reserved_bytes - {headroomBytes} >= {r.Bytes})
                         """,
                        innerCt)
                    .ConfigureAwait(false);

                if (rows == 0)
                {
                    return false;
                }

                db.Reservations.Add(r);
                await db.SaveChangesAsync(innerCt).ConfigureAwait(false);
                return true;
            },
            ct);
    }

    public Task ReleaseAsync(string reservationId, CancellationToken ct) =>
        uow.RunInTransactionAsync(
            async innerCt =>
            {
                var reservation = await db.Reservations
                    .FirstOrDefaultAsync(r => r.Id == reservationId, innerCt)
                    .ConfigureAwait(false);
                if (reservation is null)
                {
                    return;
                }

                db.Reservations.Remove(reservation);
                await db.SaveChangesAsync(innerCt).ConfigureAwait(false);

                await db.Database.ExecuteSqlInterpolatedAsync(
                        $"UPDATE partitions SET reserved_bytes = MAX(0, reserved_bytes - {reservation.Bytes}) WHERE id = {reservation.PartitionId}",
                        innerCt)
                    .ConfigureAwait(false);
            },
            ct);

    public async Task<IReadOnlyList<Reservation>> GetAllAsync(CancellationToken ct) =>
        await db.Reservations.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    public async Task<int> DeleteWhereAsync(string ownerKind, CancellationToken ct) =>
        await db.Reservations.Where(r => r.OwnerKind == ownerKind).ExecuteDeleteAsync(ct).ConfigureAwait(false);

    public async Task<int> DeleteUploadOrphansAsync(CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 DELETE FROM reservations
                 WHERE owner_kind = 'upload'
                   AND NOT EXISTS (SELECT 1 FROM uploads u WHERE u.id = reservations.owner_id)
                 """,
                ct)
            .ConfigureAwait(false);

    public async Task<int> DeleteJobOrphansAsync(CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 DELETE FROM reservations
                 WHERE owner_kind = 'job'
                   AND NOT EXISTS (SELECT 1 FROM jobs j
                                   WHERE j.id = reservations.owner_id
                                     AND j.status IN ('queued', 'running'))
                 """,
                ct)
            .ConfigureAwait(false);

    public async Task RecomputeReservedBytesAsync(CancellationToken ct) =>
        await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE partitions SET reserved_bytes = (SELECT COALESCE(SUM(bytes), 0) FROM reservations WHERE partition_id = partitions.id)",
                ct)
            .ConfigureAwait(false);
}

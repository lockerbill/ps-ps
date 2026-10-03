using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Index.Repositories;

internal sealed class PartitionRepository(PspsDbContext db) : IPartitionRepository
{
    public async Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct) =>
        await db.Partitions.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    public async Task<Partition?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Partitions.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);

    public async Task<Partition?> GetByNameAsync(string name, CancellationToken ct) =>
        await db.Partitions.AsNoTracking().FirstOrDefaultAsync(p => p.Name == name, ct).ConfigureAwait(false);

    public async Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct) =>
        await db.Partitions.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == idOrName || p.Name == idOrName, ct)
            .ConfigureAwait(false);

    public async Task AddAsync(Partition p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);
        db.Partitions.Add(p);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Only the columns a user's edit owns: partitions are read <c>AsNoTracking</c>, so the caller's
    /// copy of anything the health or upload path maintains is stale as soon as either writes, and a
    /// full-row UPDATE would silently roll that back. Excluding these properties from the change set is what
    /// keeps <see cref="AdjustUsedBytesAsync"/>, <see cref="ReservationRepository"/>,
    /// <see cref="RecordHealthAsync"/>, <see cref="RecordQuotaAsync"/> and
    /// <see cref="ClearCapacityShrinkAsync"/> the only writers of each (see
    /// <see cref="IPartitionRepository.UpdateAsync"/> for why <c>state</c>/<c>previous_state</c> are the
    /// deliberate exception). <c>config_json</c> is excluded for the same reason: a token write-back
    /// (<see cref="UpdateConfigFieldAsync"/>) may have landed since the caller read the row, and only
    /// <see cref="ReplaceConfigAsync"/> (reauth) writes the config whole (ADR-0030).</summary>
    public async Task UpdateAsync(Partition p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);

        var entry = db.Partitions.Update(p);
        entry.Property(x => x.ConfigJson).IsModified = false;
        entry.Property(x => x.UsedBytes).IsModified = false;
        entry.Property(x => x.ReservedBytes).IsModified = false;
        entry.Property(x => x.CapacityBytes).IsModified = false;
        entry.Property(x => x.ProviderUsedBytes).IsModified = false;
        entry.Property(x => x.CapacityShrunkBytes).IsModified = false;
        entry.Property(x => x.HealthOk).IsModified = false;
        entry.Property(x => x.HealthError).IsModified = false;
        entry.Property(x => x.HealthCheckedAt).IsModified = false;
        entry.Property(x => x.AuthFailure).IsModified = false;
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var partition = await db.Partitions.FirstOrDefaultAsync(p => p.Id == id, ct).ConfigureAwait(false);
        if (partition is null)
        {
            return;
        }

        db.Partitions.Remove(partition);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct) =>
        await db.Partitions
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.UsedBytes, p => p.UsedBytes + delta), ct)
            .ConfigureAwait(false);

    /// <summary>One narrow UPDATE, so it can run while another request holds a reservation on the same
    /// partition. The capacity shrink writes its own column and reads <c>used_bytes</c> in SQL rather than
    /// from a caller's snapshot, which may already be behind.</summary>
    public async Task RecordHealthAsync(
        string id,
        bool ok,
        string? error,
        DateTimeOffset checkedAt,
        bool shrinkCapacityToUsed,
        bool authFailure,
        CancellationToken ct)
    {
        var rows = db.Partitions.Where(p => p.Id == id);

        if (shrinkCapacityToUsed)
        {
            await rows.ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(p => p.HealthOk, ok)
                        .SetProperty(p => p.HealthError, error)
                        .SetProperty(p => p.HealthCheckedAt, (DateTimeOffset?)checkedAt)
                        .SetProperty(p => p.AuthFailure, authFailure)
                        .SetProperty(p => p.CapacityShrunkBytes, p => (long?)p.UsedBytes),
                    ct)
                .ConfigureAwait(false);
            return;
        }

        await rows.ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.HealthOk, ok)
                    .SetProperty(p => p.HealthError, error)
                    .SetProperty(p => p.HealthCheckedAt, (DateTimeOffset?)checkedAt)
                    .SetProperty(p => p.AuthFailure, authFailure),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>One narrow UPDATE, so it can run mid-sweep while other requests read the partition — the
    /// health-check breaker's transition into and out of <see cref="PartitionState.Unreachable"/>. Never
    /// touches <c>updated_at</c>: a state flip does not change what adapter to build, so it must not re-key
    /// the adapter registry's cache (see <see cref="RecordQuotaAsync"/> for the same reasoning).</summary>
    public async Task SetStateAsync(string id, PartitionState state, string? previousState, CancellationToken ct) =>
        await db.Partitions
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.State, state)
                    .SetProperty(p => p.PreviousState, previousState),
                ct)
            .ConfigureAwait(false);

    /// <summary>Two columns only — never <c>capacity_override_bytes</c> (the user's figure) and never
    /// <c>updated_at</c>: a health check refreshing quota must not re-key the adapter registry's cache.</summary>
    public async Task RecordQuotaAsync(string id, long? capacityBytes, long? providerUsedBytes, CancellationToken ct) =>
        await db.Partitions
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.CapacityBytes, capacityBytes)
                    .SetProperty(p => p.ProviderUsedBytes, providerUsedBytes),
                ct)
            .ConfigureAwait(false);

    /// <summary>One column only — the mirror of <see cref="RecordHealthAsync"/>'s shrink, and equally narrow
    /// so a health check can lift it while another request is mid-upload on the partition.</summary>
    public async Task ClearCapacityShrinkAsync(string id, CancellationToken ct) =>
        await db.Partitions
            .Where(p => p.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.CapacityShrunkBytes, (long?)null), ct)
            .ConfigureAwait(false);

    /// <summary>One UPDATE through SQLite's <c>json_set</c>: the other fields of <c>config_json</c> are never
    /// read into the process and written back, so this cannot carry a stale copy of any of them. The
    /// <c>updated_at</c> predicate means an adapter built before the last config commit (a PATCH or a reauth)
    /// writes nothing: its <paramref name="expectedUpdatedAt"/> no longer matches, and the answer is
    /// <c>false</c> (ADR-0030). The compare is in the stored form, unix milliseconds. The field name is
    /// interpolated into the JSON path (it cannot be a parameter there), which is why it is held to
    /// <see cref="ConfigFieldName.IsPlainIdentifier"/> first; the value is a parameter like any other. No row
    /// updated is either "moved on" or "gone", and one existence read tells the two apart.</summary>
    public async Task<bool> UpdateConfigFieldAsync(
        string partitionId,
        string field,
        string encryptedValue,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionId);
        ArgumentNullException.ThrowIfNull(encryptedValue);
        if (!ConfigFieldName.IsPlainIdentifier(field))
        {
            throw new ArgumentException("A config field name must be a plain identifier.", nameof(field));
        }

        var path = "$." + field;
        var expectedMs = expectedUpdatedAt.ToUnixTimeMilliseconds();
        var rows = await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE partitions SET config_json = json_set(config_json, {path}, {encryptedValue}) WHERE id = {partitionId} AND updated_at = {expectedMs}",
                ct)
            .ConfigureAwait(false);

        if (rows == 1)
        {
            return true;
        }

        return await db.Partitions.AsNoTracking().AnyAsync(p => p.Id == partitionId, ct).ConfigureAwait(false)
            ? false
            : throw new NotFoundException($"Partition '{partitionId}' not found.");
    }

    /// <summary>Two columns, one UPDATE: reauth's new config and the <c>updated_at</c> that re-keys the
    /// adapter registry. Nothing else on the reauth's detached copy is written.</summary>
    public async Task ReplaceConfigAsync(string partitionId, string configJson, DateTimeOffset updatedAt, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionId);
        ArgumentNullException.ThrowIfNull(configJson);

        var rows = await db.Partitions
            .Where(p => p.Id == partitionId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(p => p.ConfigJson, configJson)
                    .SetProperty(p => p.UpdatedAt, updatedAt),
                ct)
            .ConfigureAwait(false);

        if (rows == 0)
        {
            throw new NotFoundException($"Partition '{partitionId}' not found.");
        }
    }

    public async Task<int> CountBlobsAsync(string partitionId, CancellationToken ct) =>
        await db.Blobs.AsNoTracking().CountAsync(b => b.PartitionId == partitionId, ct).ConfigureAwait(false);
}

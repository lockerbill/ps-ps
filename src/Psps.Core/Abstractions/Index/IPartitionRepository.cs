using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IPartitionRepository
{
    Task<IReadOnlyList<Partition>> GetAllAsync(CancellationToken ct);

    Task<Partition?> GetByIdAsync(string id, CancellationToken ct);

    Task<Partition?> GetByNameAsync(string name, CancellationToken ct);

    Task<Partition?> GetByIdOrNameAsync(string idOrName, CancellationToken ct);

    Task AddAsync(Partition p, CancellationToken ct);

    /// <summary>Writes the columns a user's edit owns, and ONLY those. Partitions are read detached, so a
    /// caller's copy is stale the moment the health or upload path writes underneath it, and a full-row
    /// UPDATE would silently roll that back. Never written here:
    /// <list type="bullet">
    /// <item>the live counters <see cref="Partition.UsedBytes"/> and <see cref="Partition.ReservedBytes"/> —
    /// use <see cref="AdjustUsedBytesAsync"/> and <see cref="IReservationRepository"/>;</item>
    /// <item>the provider's readings <see cref="Partition.CapacityBytes"/> and
    /// <see cref="Partition.ProviderUsedBytes"/> — use <see cref="RecordQuotaAsync"/>;</item>
    /// <item>the upload path's <see cref="Partition.CapacityShrunkBytes"/> — use
    /// <see cref="RecordHealthAsync"/> / <see cref="ClearCapacityShrinkAsync"/>;</item>
    /// <item>the health outcome <see cref="Partition.HealthOk"/>, <see cref="Partition.HealthError"/>,
    /// <see cref="Partition.HealthCheckedAt"/> and <see cref="Partition.AuthFailure"/> — use
    /// <see cref="RecordHealthAsync"/>;</item>
    /// <item><see cref="Partition.ConfigJson"/> — a rotated token's write-back can land between a PATCH's
    /// read and its save, and a stale copy written back whole would roll it back (ADR-0030). Reauth writes
    /// the config through <see cref="ReplaceConfigAsync"/>, a write-back through
    /// <see cref="UpdateConfigFieldAsync"/>.</item>
    /// </list>
    ///
    /// <para><see cref="Partition.State"/> and <see cref="Partition.PreviousState"/> ARE written here,
    /// because PATCH sets them deliberately (FS §4.2). They are the one genuinely shared pair: the
    /// health-check breaker writes them too, through <see cref="SetStateAsync"/>. A PATCH that lands in the
    /// same instant as a breaker flip therefore resolves last-writer-wins — which is the intended reading,
    /// since a user setting a state by hand is an explicit instruction and the next health check re-derives
    /// the breaker's view anyway.</para></summary>
    Task UpdateAsync(Partition p, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>Single UPDATE.</summary>
    Task AdjustUsedBytesAsync(string id, long delta, CancellationToken ct);

    /// <summary>Records a health-check outcome in one UPDATE touching only <c>health_ok</c>,
    /// <c>health_error</c>, <c>health_checked_at</c> and <c>auth_failure</c> — never a whole row, so it is
    /// safe to call while another request is mid-upload on the same partition, and deliberately never
    /// <c>updated_at</c>: a health check is not a configuration change, and touching it would re-key the
    /// adapter registry's cache (rebuilding the adapter) on every scheduled sweep. When
    /// <paramref name="shrinkCapacityToUsed"/> is set it also assigns <c>capacity_shrunk_bytes = used_bytes</c>
    /// evaluated in SQL against the CURRENT used bytes (FS §5.4 step 6's capacity shrink after a provider
    /// quota error). It deliberately does NOT touch <c>capacity_bytes</c> or <c>capacity_override_bytes</c>:
    /// neither is this path's to overwrite, and a shrink written into either would be invisible to a
    /// partition whose other figure wins. The shrink caps the effective capacity
    /// (<see cref="Partition.CapacityShrunkBytes"/>) until <see cref="ClearCapacityShrinkAsync"/> lifts it on
    /// the next successful health check.</summary>
    Task RecordHealthAsync(
        string id,
        bool ok,
        string? error,
        DateTimeOffset checkedAt,
        bool shrinkCapacityToUsed,
        bool authFailure,
        CancellationToken ct);

    /// <summary>One narrow UPDATE touching only <c>state</c> and <c>previous_state</c> — the health-check
    /// breaker's transition into and out of <see cref="PartitionState.Unreachable"/> (FS §4.3, DS §5.3).
    /// Deliberately never a whole-row write (see <see cref="UpdateAsync"/>) and never <c>updated_at</c> (same
    /// reasoning as <see cref="RecordHealthAsync"/> — a breaker flip is not a configuration change): call
    /// this instead of writing a stale entity's <see cref="Partition.State"/> back.</summary>
    Task SetStateAsync(string id, PartitionState state, string? previousState, CancellationToken ct);

    /// <summary>Records what the provider reports about the account in one UPDATE touching only
    /// <c>capacity_bytes</c> and <c>provider_used_bytes</c> (FS §4.3: a health check refreshes both). Narrow
    /// for the same reason as <see cref="RecordHealthAsync"/> — it runs while other requests may be mid-upload
    /// on the partition — and deliberately separate from <see cref="Partition.CapacityOverrideBytes"/>, which
    /// is the user's figure and is never touched by a provider reading.</summary>
    Task RecordQuotaAsync(string id, long? capacityBytes, long? providerUsedBytes, CancellationToken ct);

    /// <summary>Clears <c>capacity_shrunk_bytes</c> in one UPDATE touching nothing else (and never
    /// <c>updated_at</c>, same reasoning as <see cref="RecordHealthAsync"/>). Called on the successful path
    /// of a health check: the provider is answering again, so the cap a failed upload recorded is stale
    /// (FS §5.4 step 6, "until the next successful health check").</summary>
    Task ClearCapacityShrinkAsync(string id, CancellationToken ct);

    /// <summary>Sets ONE top-level field of <c>config_json</c> to <paramref name="encryptedValue"/> in a single
    /// UPDATE — the rotated-refresh-token write-back (DS §9.1, ADR-0026) — and only while <c>updated_at</c>
    /// still equals <paramref name="expectedUpdatedAt"/>, compared in the stored form (unix milliseconds).
    /// The caller passes the <c>updated_at</c> the adapter was built from, so a PATCH or reauth that has
    /// committed since makes this a no-op answering <c>false</c> (ADR-0030); <c>true</c> means the field was
    /// written. Every other config field, every other column and deliberately <c>updated_at</c> are left
    /// alone: the adapter that rotated the token is live and already holds it, and moving <c>updated_at</c>
    /// would re-key the adapter registry's cache and rebuild it mid-request. The caller encrypts; this stores
    /// what it is given. <paramref name="field"/> must pass <see cref="ConfigFieldName.IsPlainIdentifier"/>,
    /// or <see cref="ArgumentException"/>; a partition that no longer exists is a
    /// <see cref="Errors.NotFoundException"/>.</summary>
    Task<bool> UpdateConfigFieldAsync(string partitionId, string field, string encryptedValue, DateTimeOffset expectedUpdatedAt, CancellationToken ct);

    /// <summary>Reauth's write: <c>config_json</c> and <c>updated_at</c> in one UPDATE, and no other column, so
    /// the reauth's copy of the health, quota and usage figures is never written back over newer ones.
    /// Moving <c>updated_at</c> is the point: it re-keys the adapter registry (the next caller gets an adapter
    /// built from the new grant) and it makes any write-back from an adapter built before it a no-op
    /// (<see cref="UpdateConfigFieldAsync"/>). A partition that no longer exists is a
    /// <see cref="Errors.NotFoundException"/>.</summary>
    Task ReplaceConfigAsync(string partitionId, string configJson, DateTimeOffset updatedAt, CancellationToken ct);

    Task<int> CountBlobsAsync(string partitionId, CancellationToken ct);
}

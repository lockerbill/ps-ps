using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Adapters;

/// <summary>Caches one <see cref="IStorageAdapter"/> per partition, rebuilding it whenever the partition's
/// <c>UpdatedAt</c> changes (a config edit). Secret config fields are decrypted here so adapters never see
/// ciphertext (DS §9.1). The cache is registry-owned: builds run with <see cref="CancellationToken.None"/>
/// (one caller cancelling never poisons the shared instance for everyone else), and a failed build is
/// evicted so the next caller retries rather than replaying the same failure forever.
///
/// <para>What <see cref="GetAsync"/> returns is a <see cref="LeasedAdapter"/> wrapper, not the instance the
/// factory built. Retiring an instance — because a config edit superseded it, or because
/// <see cref="InvalidateAsync"/> dropped it — takes it out of the cache immediately but disposes it only
/// once the last operation running on it has finished: the in-flight calls, the download streams still being
/// read, and the upload sessions still open all hold a lease (M4 review I2). Callers still must not cache
/// the returned adapter across requests — a retired one answers no new work — but a reference held for the
/// length of one operation is safe.</para>
///
/// <para>Every adapter it builds gets a <see cref="PartitionConfig.PersistSecret"/> bound to its partition,
/// forwarding to the <see cref="IPartitionSecretWriter"/> together with the <c>updated_at</c> the adapter was
/// built from — how a rotated refresh token reaches the stored config (ADR-0026). That write never moves
/// <c>updated_at</c>, so it never re-keys this cache: the adapter that rotated the token stays the live one.
/// It is also a compare-and-swap on that <c>updated_at</c> (ADR-0030): once a PATCH or reauth has committed,
/// the database refuses a write from an adapter built before it, whether or not this registry has retired
/// that adapter yet. A retired instance is skipped here first, without a database round trip: it has been
/// superseded or its partition is gone.</para>
///
/// <para>Given an <see cref="IPspsMetrics"/>, it also puts a <see cref="MeteredAdapter"/> between the lease
/// and the built instance, so every call the partition answers is counted under the partition's name and
/// provider kind (DS §13). Without one (tests, tools) the lease wraps the built instance directly.</para></summary>
public sealed class AdapterRegistry : IAdapterRegistry
{
    private readonly ISecretProtector _protector;
    private readonly ILogger<AdapterRegistry> _log;
    private readonly IPartitionSecretWriter? _secrets;
    private readonly IPspsMetrics? _metrics;
    private readonly IOpenUploads? _openUploads;
    private readonly ConcurrentDictionary<string, Lazy<Task<LeasedAdapter>>> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _currentKeyByPartitionId = new(StringComparer.Ordinal);

    /// <param name="secrets">Where a rotated secret is written back; null (tests, tools) means an adapter's
    /// <see cref="PartitionConfig.PersistSecret"/> is null and a rotation lives in memory only.</param>
    /// <param name="metrics">Where provider requests are counted; null means they are not.</param>
    /// <param name="openUploads">What every built adapter's empty-folder delete asks before it removes a
    /// folder (ADR-0032); null (tests, tools) means it goes by the provider's listing alone.</param>
    public AdapterRegistry(
        IEnumerable<IStorageAdapterFactory> factories,
        ISecretProtector protector,
        ILogger<AdapterRegistry> log,
        IPartitionSecretWriter? secrets = null,
        IPspsMetrics? metrics = null,
        IOpenUploads? openUploads = null)
    {
        ArgumentNullException.ThrowIfNull(factories);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        _secrets = secrets;
        _metrics = metrics;
        _openUploads = openUploads;
        Factories = factories.ToDictionary(f => f.ProviderKind, StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, IStorageAdapterFactory> Factories { get; }

    public async Task<IStorageAdapter> GetAsync(Partition partition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partition);

        var key = CacheKey(partition);
        var lazy = _cache.GetOrAdd(key, _ => new Lazy<Task<LeasedAdapter>>(() => BuildAsync(partition)));

        LeasedAdapter adapter;
        try
        {
            adapter = await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            // Don't poison the cache forever, but only remove the FAULTED entry: an unconditional
            // TryRemove(key) could evict a good Lazy a concurrently retrying caller already installed.
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<LeasedAdapter>>>(key, lazy));
            throw;
        }

        // Only now that the new instance is confirmed live do we retire a superseded one for the same
        // partition id — never before, so a concurrent caller still using the old instance is never left
        // holding a disposed adapter mid-request.
        if (_currentKeyByPartitionId.TryGetValue(partition.Id, out var previousKey) &&
            !string.Equals(previousKey, key, StringComparison.Ordinal) &&
            _cache.TryRemove(previousKey, out var stale))
        {
            await RetireQuietlyAsync(stale).ConfigureAwait(false);
        }

        _currentKeyByPartitionId[partition.Id] = key;

        return adapter;
    }

    public async Task InvalidateAsync(string partitionId)
    {
        ArgumentNullException.ThrowIfNull(partitionId);

        if (_currentKeyByPartitionId.TryRemove(partitionId, out var key) && _cache.TryRemove(key, out var lazy))
        {
            await RetireQuietlyAsync(lazy).ConfigureAwait(false);
        }
    }

    /// <summary>Always builds with <see cref="CancellationToken.None"/>: this Task is shared by every caller
    /// racing for the same partition key, so it must not be tied to any one of their cancellation tokens.</summary>
    private async Task<LeasedAdapter> BuildAsync(Partition partition)
    {
        if (!Factories.TryGetValue(partition.Provider, out var factory))
        {
            throw new ValidationException($"Unknown provider kind '{partition.Provider}'.");
        }

        var config = DecryptConfig(partition.ConfigJson, factory.ConfigSchema);

        // Assigned once the factory returns; a rotation during the build itself (OneDrive's factory probes
        // the drive) sees null, which is "not retired" — the instance about to go live.
        LeasedAdapter? built = null;
        Func<string, string, CancellationToken, Task>? persist = _secrets is { } secrets
            ? (field, value, ct) => PersistSecretAsync(secrets, partition.Id, partition.UpdatedAt, built, field, value, ct)
            : null;

        var partitionConfig = new PartitionConfig(partition.Id, partition.Name, partition.Root, config, persist);
        var adapter = await factory.CreateAsync(partitionConfig, CancellationToken.None).ConfigureAwait(false);
        built = new LeasedAdapter(
            _metrics is null ? adapter : new MeteredAdapter(adapter, _metrics, partition.Provider, partition.Name),
            log: _log,
            partitionName: partition.Name,
            openUploads: _openUploads,
            partitionId: partition.Id);
        return built;
    }

    /// <summary>The <see cref="PartitionConfig.PersistSecret"/> every built adapter gets. Skips (with a
    /// Warning naming the partition and field, never the value) when the instance that learned the value has
    /// been retired: the cheap first check. Otherwise hands it to the writer with
    /// <paramref name="builtFromUpdatedAt"/>, and the writer encrypts it, writes the one field only while the
    /// row still has that <c>updated_at</c>, and logs a refusal or its own failure.</summary>
    private async Task PersistSecretAsync(
        IPartitionSecretWriter secrets,
        string partitionId,
        DateTimeOffset builtFromUpdatedAt,
        LeasedAdapter? adapter,
        string field,
        string value,
        CancellationToken ct)
    {
        if (adapter is { IsRetired: true })
        {
            _log.LogWarning(
                "A rotated {ConfigField} for partition {PartitionId} was not written back: the adapter that obtained it has been retired (the partition was edited, re-authorised or removed)",
                field,
                partitionId);
            return;
        }

        await secrets.PersistSecretAsync(partitionId, builtFromUpdatedAt, field, value, ct).ConfigureAwait(false);
    }

    private JsonObject DecryptConfig(string configJson, ConfigSchema schema)
    {
        var config = JsonNode.Parse(configJson) as JsonObject ?? [];

        foreach (var name in schema.SecretFieldNames)
        {
            if (!config.TryGetPropertyValue(name, out var node) || node is null)
            {
                continue;
            }

            if (node.GetValueKind() != System.Text.Json.JsonValueKind.String)
            {
                continue;
            }

            var value = node.GetValue<string>();
            if (_protector.IsProtected(value))
            {
                config[name] = _protector.Unprotect(value);
            }
        }

        return config;
    }

    /// <summary>Retires the instance rather than disposing it outright: it leaves the cache now, and the
    /// wrapper tears the real adapter down once nothing is using it any more.</summary>
    private async Task RetireQuietlyAsync(Lazy<Task<LeasedAdapter>> lazy)
    {
        try
        {
            var adapter = await lazy.Value.ConfigureAwait(false);
            await adapter.Retire().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best effort: the instance being replaced never built successfully or failed to dispose;
            // either way it is no longer reachable from the cache.
            _log.LogWarning(ex, "Failed to dispose a superseded storage adapter instance.");
        }
    }

    private static string CacheKey(Partition partition) => $"{partition.Id}:{partition.UpdatedAt.UtcTicks}";
}

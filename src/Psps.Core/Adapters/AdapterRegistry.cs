using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Adapters;

/// <summary>Caches one <see cref="IStorageAdapter"/> per partition, rebuilding it whenever the partition's
/// <c>UpdatedAt</c> changes (a config edit). Secret config fields are decrypted here so adapters never see
/// ciphertext (DS §9.1). The cache is registry-owned: builds run with <see cref="CancellationToken.None"/>
/// (one caller cancelling never poisons the shared instance for everyone else), and a failed build is
/// evicted so the next caller retries rather than replaying the same failure forever. Callers must not cache
/// the returned <see cref="IStorageAdapter"/> across requests — a config edit or <see cref="InvalidateAsync"/>
/// can dispose it out from under a stale reference; always call <see cref="GetAsync"/> again.</summary>
public sealed class AdapterRegistry : IAdapterRegistry
{
    private readonly ISecretProtector _protector;
    private readonly ILogger<AdapterRegistry> _log;
    private readonly ConcurrentDictionary<string, Lazy<Task<IStorageAdapter>>> _cache = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _currentKeyByPartitionId = new(StringComparer.Ordinal);

    public AdapterRegistry(IEnumerable<IStorageAdapterFactory> factories, ISecretProtector protector, ILogger<AdapterRegistry> log)
    {
        ArgumentNullException.ThrowIfNull(factories);
        _protector = protector ?? throw new ArgumentNullException(nameof(protector));
        _log = log ?? throw new ArgumentNullException(nameof(log));
        Factories = factories.ToDictionary(f => f.ProviderKind, StringComparer.Ordinal);
    }

    public IReadOnlyDictionary<string, IStorageAdapterFactory> Factories { get; }

    public async Task<IStorageAdapter> GetAsync(Partition partition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partition);

        var key = CacheKey(partition);
        var lazy = _cache.GetOrAdd(key, _ => new Lazy<Task<IStorageAdapter>>(() => BuildAsync(partition)));

        IStorageAdapter adapter;
        try
        {
            adapter = await lazy.Value.ConfigureAwait(false);
        }
        catch
        {
            // Don't poison the cache forever, but only remove the FAULTED entry: an unconditional
            // TryRemove(key) could evict a good Lazy a concurrently retrying caller already installed.
            _cache.TryRemove(new KeyValuePair<string, Lazy<Task<IStorageAdapter>>>(key, lazy));
            throw;
        }

        // Only now that the new instance is confirmed live do we retire a superseded one for the same
        // partition id — never before, so a concurrent caller still using the old instance is never left
        // holding a disposed adapter mid-request.
        if (_currentKeyByPartitionId.TryGetValue(partition.Id, out var previousKey) &&
            !string.Equals(previousKey, key, StringComparison.Ordinal) &&
            _cache.TryRemove(previousKey, out var stale))
        {
            await DisposeQuietlyAsync(stale).ConfigureAwait(false);
        }

        _currentKeyByPartitionId[partition.Id] = key;

        return adapter;
    }

    public async Task InvalidateAsync(string partitionId)
    {
        ArgumentNullException.ThrowIfNull(partitionId);

        if (_currentKeyByPartitionId.TryRemove(partitionId, out var key) && _cache.TryRemove(key, out var lazy))
        {
            await DisposeQuietlyAsync(lazy).ConfigureAwait(false);
        }
    }

    /// <summary>Always builds with <see cref="CancellationToken.None"/>: this Task is shared by every caller
    /// racing for the same partition key, so it must not be tied to any one of their cancellation tokens.</summary>
    private async Task<IStorageAdapter> BuildAsync(Partition partition)
    {
        if (!Factories.TryGetValue(partition.Provider, out var factory))
        {
            throw new ValidationException($"Unknown provider kind '{partition.Provider}'.");
        }

        var config = DecryptConfig(partition.ConfigJson, factory.ConfigSchema);
        var partitionConfig = new PartitionConfig(partition.Id, partition.Name, partition.Root, config);
        return await factory.CreateAsync(partitionConfig, CancellationToken.None).ConfigureAwait(false);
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

    private async Task DisposeQuietlyAsync(Lazy<Task<IStorageAdapter>> lazy)
    {
        try
        {
            var adapter = await lazy.Value.ConfigureAwait(false);
            await adapter.DisposeAsync().ConfigureAwait(false);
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

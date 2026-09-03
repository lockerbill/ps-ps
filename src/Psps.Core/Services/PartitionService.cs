using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

public sealed class PartitionService(
    IPartitionRepository partitions,
    INodeRepository nodes,
    IBlobRepository blobs,
    IAdapterRegistry adapters,
    ISecretProtector protector,
    IUnitOfWork uow,
    IClock clock)
{
    public async Task<IReadOnlyList<Partition>> ListAsync(CancellationToken ct) =>
        await partitions.GetAllAsync(ct).ConfigureAwait(false);

    public async Task<Partition> GetAsync(string idOrName, CancellationToken ct) =>
        await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

    /// <summary>Validates name uniqueness and config schema, encrypts secret config fields, then runs a
    /// pre-flight (health check, root folder, quota) against a throwaway adapter before persisting.</summary>
    public async Task<Partition> AddAsync(PartitionCreate create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);

        if (await partitions.GetByNameAsync(create.Name, ct).ConfigureAwait(false) is not null)
        {
            throw new AlreadyExistsException($"Partition '{create.Name}' already exists.");
        }

        if (!adapters.Factories.TryGetValue(create.Provider, out var factory))
        {
            throw new ValidationException($"Unknown provider '{create.Provider}'.");
        }

        var problems = factory.ConfigSchema.Validate(create.Config);
        if (problems.Count > 0)
        {
            throw new ValidationException(string.Join(" ", problems));
        }

        var root = string.IsNullOrEmpty(create.Root) ? "ps-ps" : create.Root;
        var now = clock.UtcNow;
        var partition = new Partition
        {
            Id = Id.New(Id.Partition),
            Name = create.Name,
            Provider = create.Provider,
            Root = root,
            State = PartitionState.Active,
            Tags = create.Tags?.ToList() ?? [],
            Priority = create.Priority ?? 0,
            ConfigJson = EncryptConfig(create.Config, factory.ConfigSchema).ToJsonString(),
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Pre-flight against a throwaway adapter built straight from the (plaintext) submitted config —
        // the persisted, encrypted config only needs to round-trip through the registry later.
        var preflightConfig = new PartitionConfig(partition.Id, partition.Name, partition.Root, create.Config);
        var adapter = await factory.CreateAsync(preflightConfig, ct).ConfigureAwait(false);
        try
        {
            var health = await adapter.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!health.Ok)
            {
                throw new PartitionUnavailableException(partition.Name, health.Error ?? $"Partition '{partition.Name}' failed its health check.");
            }

            await adapter.EnsureFolderAsync(ProviderPath.Root, ct).ConfigureAwait(false);
            var quota = await adapter.GetQuotaAsync(ct).ConfigureAwait(false);
            partition.CapacityBytes = quota.CapacityBytes;
            partition.ProviderUsedBytes = quota.UsedBytes;
        }
        finally
        {
            await adapter.DisposeAsync().ConfigureAwait(false);
        }

        if (TryReadInteger(create.Config, "capacityBytes", out var capacityOverride))
        {
            partition.CapacityOverrideBytes = capacityOverride;
        }

        await partitions.AddAsync(partition, ct).ConfigureAwait(false);
        return partition;
    }

    /// <summary>Refuses when the partition still holds blobs unless <paramref name="force"/> is set. M1
    /// interim (FS §4.2): forcing does not delete provider objects — it abandons the index entries for
    /// this partition's blobs, so the files they backed show as missing.</summary>
    public async Task RemoveAsync(string idOrName, bool force, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        var blobCount = await partitions.CountBlobsAsync(partition.Id, ct).ConfigureAwait(false);
        if (blobCount > 0 && !force)
        {
            throw new ConflictException($"Partition '{partition.Name}' still holds {blobCount} blob(s); pass force to remove anyway.");
        }

        if (blobCount > 0)
        {
            await foreach (var node in EnumerateLiveFilesOnPartitionAsync(partition.Id, ct).ConfigureAwait(false))
            {
                var capturedNode = node;
                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        if (capturedNode.BlobId is not null)
                        {
                            await blobs.DeleteAsync(capturedNode.BlobId, innerCt).ConfigureAwait(false);
                        }

                        capturedNode.BlobId = null;
                        capturedNode.State = NodeState.Missing;
                        await nodes.UpdateAsync(capturedNode, innerCt).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }
        }

        await partitions.DeleteAsync(partition.Id, ct).ConfigureAwait(false);
        await adapters.InvalidateAsync(partition.Id).ConfigureAwait(false);
    }

    public JsonObject Redact(Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);

        var config = JsonNode.Parse(p.ConfigJson) as JsonObject ?? [];
        if (adapters.Factories.TryGetValue(p.Provider, out var factory))
        {
            foreach (var name in factory.ConfigSchema.SecretFieldNames)
            {
                if (config.ContainsKey(name))
                {
                    config[name] = "***";
                }
            }
        }

        return config;
    }

    /// <summary>Reads a JSON integer field regardless of whether the node is JsonElement-backed (config
    /// parsed off the wire) or CLR-value-backed (config built in-process, e.g. by tests) — <c>JsonValue</c>
    /// only round-trips <c>TryGetValue&lt;T&gt;</c> for the exact CLR type it was constructed with unless it
    /// is JsonElement-backed.</summary>
    private static bool TryReadInteger(JsonObject config, string name, out long value)
    {
        value = 0;
        if (!config.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out long asLong))
        {
            value = asLong;
            return true;
        }

        if (jsonValue.TryGetValue(out int asInt))
        {
            value = asInt;
            return true;
        }

        if (jsonValue.TryGetValue(out double asDouble))
        {
            value = (long)asDouble;
            return true;
        }

        return false;
    }

    private JsonObject EncryptConfig(JsonObject source, ConfigSchema schema)
    {
        var clone = JsonNode.Parse(source.ToJsonString()) as JsonObject ?? [];
        foreach (var name in schema.SecretFieldNames)
        {
            if (clone.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var plaintext))
            {
                clone[name] = protector.Protect(plaintext);
            }
        }

        return clone;
    }

    /// <summary>Every live file's blob is fetched to check its partition. M1 has no dedup, so a blob has at
    /// most one referencing node; a dedicated "blobs by partition" repository query would avoid this
    /// whole-namespace scan (a candidate for a later milestone).</summary>
    private async IAsyncEnumerable<Node> EnumerateLiveFilesOnPartitionAsync(string partitionId, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var node in nodes.StreamLiveFilesUnderAsync(VirtualPath.Root, ct).ConfigureAwait(false))
        {
            if (node.BlobId is null)
            {
                continue;
            }

            var blob = await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
            if (blob is not null && string.Equals(blob.PartitionId, partitionId, StringComparison.Ordinal))
            {
                yield return node;
            }
        }
    }
}

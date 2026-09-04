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

            partition.HealthOk = true;
            partition.HealthCheckedAt = clock.UtcNow;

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
            // Stream every blob on the partition directly (not "every live file that happens to reference
            // one") — a holder node that is trashed or already Missing must still be abandoned cleanly, or
            // its blob row would dangle past the partition's own deletion.
            await foreach (var blob in blobs.StreamByPartitionAsync(partition.Id, ct).ConfigureAwait(false))
            {
                var holderNode = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false);
                var capturedBlob = blob;

                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        // FK-safe order: null the holder's reference before deleting the blob row.
                        if (holderNode is not null)
                        {
                            holderNode.BlobId = null;
                            holderNode.State = NodeState.Missing;
                            await nodes.UpdateAsync(holderNode, innerCt).ConfigureAwait(false);
                        }

                        await blobs.DeleteAsync(capturedBlob.Id, innerCt).ConfigureAwait(false);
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
        if (!adapters.Factories.TryGetValue(p.Provider, out var factory))
        {
            // No schema to tell secrets from plain fields (a provider that was removed, or a config written
            // by a newer build). Redact EVERYTHING: returning the raw values could hand out a credential,
            // and returning the stored ciphertext ("enc:v1:...") is no better — it is still secret material
            // leaving the process (DS §9.1).
            var redacted = new JsonObject();
            foreach (var (name, _) in config)
            {
                redacted[name] = "***";
            }

            return redacted;
        }

        foreach (var name in factory.ConfigSchema.SecretFieldNames)
        {
            if (config.ContainsKey(name))
            {
                config[name] = "***";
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
}

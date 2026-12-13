using System.Text.Json.Nodes;
using Psps.Adapters.Contract.Fakes;
using Psps.Adapters.LocalFs;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;

namespace Psps.Server.Tests.Fakes;

/// <summary>Stands in for the <c>s3</c> provider without a bucket: the REAL <see cref="S3AdapterFactory"/>'s
/// config schema and provider checks — so which fields are secret (<c>accessKeyId</c>,
/// <c>secretAccessKey</c>) is decided by production code — over a LocalFs directory per partition name
/// under <paramref name="backingRoot"/>. With <paramref name="healthy"/> false every health check fails the
/// way an unreachable endpoint does, so <c>PartitionService.AddAsync</c>'s pre-flight refuses the add AFTER
/// it has held the plaintext config. Registered through <c>AdapterFactoryOverrides.ReplaceAdapterFactory</c>.</summary>
public sealed class StubS3AdapterFactory(string backingRoot, bool healthy = true) : IStorageAdapterFactory
{
    private readonly S3AdapterFactory _real = new();
    private readonly LocalFsAdapterFactory _backing = new();

    public string ProviderKind => "s3";

    public ConfigSchema ConfigSchema => _real.ConfigSchema;

    public IOAuthFlow? OAuth => null;

    public IReadOnlyList<string> ValidateConfig(JsonObject config) => _real.ValidateConfig(config);

    public async Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);

        var directory = Path.Combine(backingRoot, config.Name);
        Directory.CreateDirectory(directory);
        var adapter = await _backing
            .CreateAsync(config with { Config = new JsonObject { ["path"] = directory } }, ct)
            .ConfigureAwait(false);

        if (healthy)
        {
            return adapter;
        }

        return new FaultyAdapter(adapter, new FaultyAdapterSettings
        {
            FaultInjector = (operation, _) => operation == FaultyAdapter.OpHealth
                ? new StorageUnavailableException(ProviderKind, "check health failed: HTTP 503.")
                : null,
        });
    }
}

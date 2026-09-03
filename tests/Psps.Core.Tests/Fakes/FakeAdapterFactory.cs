using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Tests.Fakes;

/// <summary>Configurable <see cref="IStorageAdapterFactory"/> fake: a schema with one plain field ("path")
/// and one secret field ("secret"), returning a caller-supplied (or default) <see cref="InMemoryAdapter"/>.</summary>
public sealed class FakeAdapterFactory(string providerKind = "fake", IStorageAdapter? adapter = null) : IStorageAdapterFactory
{
    public string ProviderKind { get; } = providerKind;

    public IStorageAdapter Adapter { get; set; } = adapter ?? new InMemoryAdapter();

    public ConfigSchema ConfigSchema { get; } = new(
    [
        new ConfigField("path", "string", Required: true, Secret: false),
        new ConfigField("secret", "string", Required: false, Secret: true),
        new ConfigField("capacityBytes", "integer", Required: false, Secret: false),
    ]);

    public IOAuthFlow? OAuth => null;

    public List<PartitionConfig> CreateCalls { get; } = [];

    public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        CreateCalls.Add(config);
        return Task.FromResult(Adapter);
    }
}

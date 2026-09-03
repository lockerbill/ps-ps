using System.Text.Json.Nodes;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.LocalFs;

public sealed class LocalFsContractTests(AdapterFixture fixture) : StorageAdapterContractTests, IClassFixture<AdapterFixture>
{
    private const long TestCapacityBytes = 100L * 1024 * 1024;

    protected override long? ConfiguredCapacityBytes => TestCapacityBytes;

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        var factory = new LocalFsAdapterFactory();
        var config = new PartitionConfig(
            "p_test",
            "test",
            "ps-ps",
            new JsonObject
            {
                ["path"] = fixture.RootPath,
                ["capacityBytes"] = TestCapacityBytes,
            });

        return factory.CreateAsync(config, CancellationToken.None);
    }

    protected override Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        var osPath = Path.Combine(fixture.RootPath, "ps-ps", path.Value.Replace('/', Path.DirectorySeparatorChar));
        return Task.FromResult(File.Exists(osPath) ? File.ReadAllBytes(osPath) : null);
    }
}

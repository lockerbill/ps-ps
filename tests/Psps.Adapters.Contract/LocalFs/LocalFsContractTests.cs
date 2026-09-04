using System.Text.Json.Nodes;
using FluentAssertions;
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

    [Fact]
    public async Task PutAsync_reports_the_provider_hash_kind_md5()
    {
        await using var adapter = await CreateAdapterAsync();
        var bytes = "hash kind"u8.ToArray();
        using var content = new MemoryStream(bytes);

        var putResult = await adapter.PutAsync(UniquePath("kind.txt"), content, bytes.Length, new PutOptions(), CancellationToken.None);

        putResult.ProviderHash.Should().Be(putResult.Md5);
        putResult.ProviderHashKind.Should().Be("md5");
    }

    [Fact]
    public async Task Resumable_complete_reports_the_provider_hash_kind_md5()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("resumable-kind.bin");
        var bytes = "hash kind, resumed"u8.ToArray();

        await using var session = await adapter.BeginUploadAsync(path, bytes.Length, new PutOptions(), CancellationToken.None);
        using (var content = new MemoryStream(bytes))
        {
            await session.WritePartAsync(1, content, bytes.Length, CancellationToken.None);
        }

        var putResult = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        putResult.ProviderHash.Should().Be(putResult.Md5);
        putResult.ProviderHashKind.Should().Be("md5");
    }

    protected override Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        var osPath = Path.Combine(fixture.RootPath, "ps-ps", path.Value.Replace('/', Path.DirectorySeparatorChar));
        return Task.FromResult(File.Exists(osPath) ? File.ReadAllBytes(osPath) : null);
    }
}

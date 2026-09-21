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

    /// <summary>M10.3 review fix: <c>StatAsync(root)</c> must never look OUTSIDE the configured root — the
    /// parent directory <c>PathContainment</c> exists to keep this adapter out of. Before the fix,
    /// resolving the case-insensitive stored spelling for the root's OWN entry (there is none to resolve —
    /// the root has no sibling to collide with) enumerated the root's parent directory; if that parent could
    /// not be listed, a previously-trivial <c>StatAsync(root)</c> failed. POSIX-only (permission bits), so it
    /// is skipped on Windows, where directory listing is gated by ACLs instead.</summary>
    [Fact]
    public async Task StatAsync_of_root_succeeds_even_when_its_parent_directory_cannot_be_listed()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows gates directory listing via ACLs, not POSIX permission bits; this fact is POSIX-only.");
            return; // unreachable (Assert.Skip throws) — satisfies the CA1416 platform-guard flow analysis
        }

        var parent = Path.Combine(Path.GetTempPath(), "psps-tests", $"unlistable-parent-{Guid.NewGuid():N}");
        var factory = new LocalFsAdapterFactory();
        var config = new PartitionConfig("p_test", "test", "", new JsonObject { ["path"] = parent });

        await using var adapter = await factory.CreateAsync(config, CancellationToken.None); // creates <parent>/ps-ps

        File.SetUnixFileMode(parent, UnixFileMode.None);
        try
        {
            var stat = await adapter.StatAsync(ProviderPath.Root, CancellationToken.None);

            stat.Should().NotBeNull("a root that plainly exists must still stat successfully");
            stat!.IsFolder.Should().BeTrue();
            stat.Path.Should().Be(ProviderPath.Root);
        }
        finally
        {
            File.SetUnixFileMode(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Directory.Delete(parent, recursive: true);
        }
    }
}

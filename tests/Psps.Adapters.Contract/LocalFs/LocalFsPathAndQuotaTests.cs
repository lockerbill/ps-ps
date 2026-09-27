using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.LocalFs;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.LocalFs;

/// <summary>LocalFs-specific behaviour that is not part of the cross-provider contract: OS path containment,
/// the Windows name limitations, partition-root validation, and the used-bytes cache
/// (<c>docs/providers/localfs.md</c>).</summary>
public sealed class LocalFsPathAndQuotaTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "psps-localfs-paths-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_base))
        {
            Directory.Delete(_base, recursive: true);
        }
    }

    [Fact]
    public async Task Drive_rooted_segment_never_writes_outside_the_partition_root()
    {
        await using var adapter = await CreateAdapterAsync();
        // Path.Combine(root, "C:evil.txt") on Windows returns "C:evil.txt" — the root is discarded and the
        // write lands in the current directory of drive C:.
        var path = ProviderPath.Parse("C:evil.txt");
        var escaped = Path.GetFullPath("C:evil.txt");

        if (OperatingSystem.IsWindows())
        {
            var act = async () => await PutTextAsync(adapter, path, "pwned");

            await act.Should().ThrowAsync<StorageException>();
            File.Exists(escaped).Should().BeFalse();
        }
        else
        {
            // On Unix "C:evil.txt" is an ordinary file name: it must simply stay inside the root.
            await PutTextAsync(adapter, path, "pwned");
            File.Exists(Path.Combine(_base, "ps-ps", "C:evil.txt")).Should().BeTrue();
        }
    }

    [Fact]
    public async Task DotDot_segment_is_rejected()
    {
        await using var adapter = await CreateAdapterAsync();

        // ProviderPath.Parse rejects "..", so only a raw construction can carry it this far.
        var act = async () => await PutTextAsync(adapter, new ProviderPath("sub/../.."), "pwned");

        await act.Should().ThrowAsync<StorageException>();
    }

    [Theory]
    [InlineData("NUL")]
    [InlineData("nul.txt")]
    [InlineData("COM1")]
    [InlineData("a.")]
    [InlineData("a ")]
    [InlineData("a?b.txt")]
    public async Task Windows_unstorable_names_are_rejected(string name)
    {
        if (!OperatingSystem.IsWindows())
        {
            return; // these names are perfectly storable elsewhere; the virtual namespace still allows them.
        }

        await using var adapter = await CreateAdapterAsync();

        var act = async () => await PutTextAsync(adapter, new ProviderPath(name), "x");

        (await act.Should().ThrowAsync<StorageException>())
            .Which.Message.Should().Contain("not storable");
    }

    [Fact]
    public async Task Factory_rejects_a_partition_root_that_escapes_the_configured_path()
    {
        var act = async () => await CreateAdapterAsync(root: "..");

        (await act.Should().ThrowAsync<StorageException>())
            .Which.Message.Should().Contain("escapes the partition root");
    }

    /// <summary>LocalFs' directory delete never takes content with it, but without the folder lease a put that
    /// has just created its parent directory can find it removed before it opens the file (ADR-0024).</summary>
    [Fact]
    public async Task Does_not_advertise_an_atomic_empty_folder_delete()
    {
        await using var adapter = await CreateAdapterAsync();

        adapter.Capabilities.Should().NotHaveFlag(AdapterCapabilities.AtomicEmptyFolderDelete);
    }

    [Fact]
    public async Task Used_bytes_are_cached_for_the_configured_ttl()
    {
        await using var cached = await CreateAdapterAsync(usedBytesCacheSeconds: 3600);
        await using var uncached = await CreateAdapterAsync(usedBytesCacheSeconds: 0);

        var firstCached = (await cached.GetQuotaAsync(CancellationToken.None)).UsedBytes;
        var firstUncached = (await uncached.GetQuotaAsync(CancellationToken.None)).UsedBytes;
        firstCached.Should().Be(0);
        firstUncached.Should().Be(0);

        await PutTextAsync(uncached, ProviderPath.Parse("cache/file.txt"), "0123456789");

        // Same underlying directory: the TTL-0 adapter walks again and sees the new bytes; the cached one
        // still serves its (now stale) first walk.
        (await uncached.GetQuotaAsync(CancellationToken.None)).UsedBytes.Should().Be(10);
        (await cached.GetQuotaAsync(CancellationToken.None)).UsedBytes.Should().Be(0);
    }

    private Task<IStorageAdapter> CreateAdapterAsync(string root = "ps-ps", int? usedBytesCacheSeconds = null)
    {
        Directory.CreateDirectory(_base);

        var config = new JsonObject { ["path"] = _base };
        if (usedBytesCacheSeconds is { } seconds)
        {
            config["usedBytesCacheSeconds"] = seconds;
        }

        var factory = new LocalFsAdapterFactory();
        return factory.CreateAsync(new PartitionConfig("p_test", "test", root, config), CancellationToken.None);
    }

    private static async Task PutTextAsync(IStorageAdapter adapter, ProviderPath path, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        using var stream = new MemoryStream(bytes);
        await adapter.PutAsync(path, stream, bytes.Length, new PutOptions(), CancellationToken.None);
    }
}

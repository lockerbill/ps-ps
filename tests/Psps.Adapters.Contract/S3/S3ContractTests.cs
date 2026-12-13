using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>The whole adapter contract, run against a real S3 implementation (MinIO in Docker), plus the
/// facts that are specific to S3: ETag-shaped provider hashes, the 5 MiB minimum for non-final parts, and
/// the response disposal that a keyed HTTP connection pool cares about.</summary>
[Collection("minio")]
public sealed class S3ContractTests(MinioFixture fixture) : StorageAdapterContractTests
{
    private const long TestCapacityBytes = 10L << 30;
    private const string RootPrefix = "ps-ps/";

    /// <summary>S3 rejects every part but the last below 5 MiB, so the inherited resumable round-trips pad
    /// their leading parts to it.</summary>
    protected override int MinNonFinalPartSize => 5 * 1024 * 1024;

    protected override long? ConfiguredCapacityBytes => TestCapacityBytes;

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var config = new PartitionConfig("p_test", "test", "ps-ps", fixture.Config(TestCapacityBytes));
        return new S3AdapterFactory().CreateAsync(config, CancellationToken.None);
    }

    protected override async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        try
        {
            using var response = await fixture.RawClient.GetObjectAsync(MinioFixture.Bucket, RootPrefix + path.Value);
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchKey" or "NotFound")
        {
            // Also the answer for a multipart upload that is still in progress: S3 has no object at the
            // key until CompleteMultipartUpload, which the rewind fact relies on.
            return null;
        }
    }

    /// <summary>I6: S3 multipart really does accept parts in any order, but the adapter must not advertise
    /// it. Core's part buffer reorders for every adapter (ADR-0014) and the running whole-object MD5 of
    /// DS §6.2 is only defined in order, so the session's <c>SupportsUnorderedParts => false</c> is the
    /// authoritative answer and the capability flag would contradict it.</summary>
    [Fact]
    public async Task Does_not_advertise_UnorderedParts_and_its_session_agrees()
    {
        await using var adapter = await CreateAdapterAsync();

        adapter.Capabilities.HasFlag(AdapterCapabilities.UnorderedParts).Should().BeFalse();

        var session = await adapter.BeginUploadAsync(
            UniquePath("ordered-parts.bin"), totalLength: null, new PutOptions(), CancellationToken.None);
        try
        {
            session.SupportsUnorderedParts.Should().BeFalse();
        }
        finally
        {
            await session.AbortAsync(CancellationToken.None);
        }
    }

    /// <summary>S3's empty-folder delete removes one marker object and leaves the rest of the prefix alone, so
    /// it cannot lose content and the registry's wrapper takes no folder lease for it (ADR-0024).</summary>
    [Fact]
    public async Task Advertises_an_atomic_empty_folder_delete()
    {
        await using var adapter = await CreateAdapterAsync();

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.AtomicEmptyFolderDelete);
    }

    /// <summary>Ruling (i): a single-request <c>CopyObject</c> writes the destination afresh, so the copy
    /// reports the ETag its OWN response carried — no second HEAD — and Core records it. Here the source is
    /// already single-part, so the value simply matches; the multipart case in
    /// <c>S3LargeObjectTests</c> is the one where it genuinely diverges.</summary>
    [Fact]
    public async Task CopyAsync_reports_the_destinations_own_etag_as_an_md5_provider_hash()
    {
        await using var adapter = await CreateAdapterAsync();
        var from = UniquePath("copy-hash-src.txt");
        var to = UniquePath("copy-hash-dst.txt");
        var bytes = "copy reports its hash"u8.ToArray();
        using var content = new MemoryStream(bytes);
        var put = await adapter.PutAsync(from, content, bytes.Length, new PutOptions(), CancellationToken.None);

        var copied = await adapter.CopyAsync(put.Ref, to, CancellationToken.None);

        copied.ProviderHashKind.Should().Be("md5");
        copied.ProviderHash.Should().Be(Convert.ToHexStringLower(MD5.HashData(bytes)));
        copied.ProviderHash.Should().Be((await adapter.StatAsync(to, CancellationToken.None))!.ProviderHash);
    }

    [Fact]
    public async Task PutAsync_reports_kind_md5_and_ETag_equals_md5()
    {
        await using var adapter = await CreateAdapterAsync();
        var bytes = "single-request put"u8.ToArray();
        using var content = new MemoryStream(bytes);

        var result = await adapter.PutAsync(UniquePath("etag.txt"), content, bytes.Length, new PutOptions(), CancellationToken.None);

        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(bytes)));
        result.ProviderHash.Should().Be(result.Md5);
        result.ProviderHashKind.Should().Be("md5");
        result.ETag!.Trim('"').Should().Be(result.Md5);
    }

    [Fact]
    public async Task Resumable_complete_reports_kind_composite_etag_matching_CompositeETag_Compute()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("composite.bin");
        var bytes = "one part is still a multipart upload"u8.ToArray();

        await using var session = await adapter.BeginUploadAsync(path, bytes.Length, new PutOptions(), CancellationToken.None);
        using (var content = new MemoryStream(bytes))
        {
            await session.WritePartAsync(1, content, bytes.Length, CancellationToken.None);
        }

        var result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);

        var expected = CompositeETag.Compute([MD5.HashData(bytes)]);
        result.ProviderHash.Should().Be(expected);
        result.ProviderHashKind.Should().Be("composite-etag");
        result.ETag!.Trim('"').Should().Be(expected);
        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(bytes)));
    }

    [Fact]
    public async Task Stat_of_a_multipart_object_reports_composite_etag()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("composite-stat.bin");
        var bytes = "stat me"u8.ToArray();

        await using (var session = await adapter.BeginUploadAsync(path, bytes.Length, new PutOptions(), CancellationToken.None))
        {
            using var content = new MemoryStream(bytes);
            await session.WritePartAsync(1, content, bytes.Length, CancellationToken.None);
            await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);
        }

        var stat = await adapter.StatAsync(path, CancellationToken.None);

        stat.Should().NotBeNull();
        stat!.ProviderHashKind.Should().Be("composite-etag");
        stat.ProviderHash.Should().Be(CompositeETag.Compute([MD5.HashData(bytes)]));
        stat.Md5.Should().BeNull("a composite ETag is not the object's MD5");
    }

    [Fact]
    public async Task List_root_of_an_empty_prefix_yields_nothing()
    {
        await using var adapter = await CreateAdapterAsync();

        var entries = new List<ObjectInfo>();
        await foreach (var entry in adapter.ListAsync(UniquePath("nothing-here"), recursive: false, CancellationToken.None))
        {
            entries.Add(entry);
        }

        entries.Should().BeEmpty();
    }

    [Fact]
    public async Task WritePartAsync_rejects_a_small_non_final_part_with_a_clear_message()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("too-small.bin");
        var part = new byte[1024];

        // 1 KiB as part 1 of an upload that is big enough to be split legally: S3 would only report
        // EntityTooSmall at completion, with the whole upload already lost.
        await using var session = await adapter.BeginUploadAsync(path, (5 * 1024 * 1024) + 1024, new PutOptions(), CancellationToken.None);
        using var content = new MemoryStream(part);

        var act = async () => await session.WritePartAsync(1, content, part.Length, CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("5 MiB");
        await session.AbortAsync(CancellationToken.None);
    }

    [Fact]
    public async Task OpenReadAsync_disposing_the_stream_releases_the_response()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("release.txt");
        var bytes = Encoding.UTF8.GetBytes(new string('x', 4096));
        using var content = new MemoryStream(bytes);
        var put = await adapter.PutAsync(path, content, bytes.Length, new PutOptions(), CancellationToken.None);

        for (var i = 0; i < 2; i++)
        {
            await using var stream = await adapter.OpenReadAsync(put.Ref, null, CancellationToken.None);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, TestContext.Current.CancellationToken);
            buffer.Length.Should().Be(bytes.Length);
        }
    }

    [Fact]
    public async Task Move_onto_itself_is_a_no_op()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("self-move.txt");
        var bytes = "still here"u8.ToArray();
        using var content = new MemoryStream(bytes);
        var put = await adapter.PutAsync(path, content, bytes.Length, new PutOptions(), CancellationToken.None);

        var moved = await adapter.MoveAsync(put.Ref, path, CancellationToken.None);

        moved.Ref.Should().Be(put.Ref);
        moved.ProviderHash.Should().BeNull("nothing was rewritten, so there is no new provider hash to report");
        (await ReadRawAsync(path)).Should().Equal(bytes);
    }
}

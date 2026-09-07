using System.Security.Cryptography;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>The paths the contract suite cannot reach at real sizes: an object above
/// <see cref="S3Limits.SingleRequestMax"/> goes up as an internal multipart upload, and a copy above it is
/// stitched together from <c>UploadPartCopy</c> ranges. Both branches are exercised against a real S3
/// implementation (MinIO) with the limits shrunk to MinIO's own 5 MiB part floor, so a 12 MiB payload is
/// three parts (5 + 5 + 2 MiB) instead of the terabytes the production limits would need.
///
/// <para>The adapter is constructed directly rather than through <see cref="S3AdapterFactory"/>: the
/// factory always passes <see cref="S3Limits.Default"/>, which is the point of the limits being a
/// record.</para></summary>
[Collection("minio")]
public sealed class S3LargeObjectTests(MinioFixture fixture)
{
    private const long TestCapacityBytes = 10L << 30;
    private const string RootPrefix = "ps-ps/";
    private const int PartSize = 5 << 20;
    private const int PayloadSize = 12 << 20;

    /// <summary>MinIO enforces S3's 5 MiB minimum on every non-final part, for <c>UploadPart</c> and
    /// <c>UploadPartCopy</c> alike, so the shrunk limits cannot go below it.</summary>
    private static readonly S3Limits SmallLimits = new(
        SingleRequestMax: 8 << 20,
        InternalPartSize: PartSize,
        CopyPartSize: PartSize,
        MinPartSize: PartSize);

    [Fact]
    public async Task PutAsync_above_the_single_request_limit_uploads_as_multipart_and_reports_a_composite_ETag()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("big.bin");
        var payload = Payload(PayloadSize);

        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);

        var result = await adapter.PutAsync(path, content, payload.Length, new PutOptions(), CancellationToken.None);

        result.Size.Should().Be(PayloadSize);
        result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(payload)));
        result.ProviderHashKind.Should().Be("composite-etag");
        result.ProviderHash.Should().Be(CompositeETag.Compute(
        [
            MD5.HashData(payload.AsSpan(0, PartSize).ToArray()),
            MD5.HashData(payload.AsSpan(PartSize, PartSize).ToArray()),
            MD5.HashData(payload.AsSpan(2 * PartSize).ToArray()),
        ]));

        (await ReadRawAsync(path))!.AsSpan().SequenceEqual(payload).Should().BeTrue("the object's bytes must be the payload");

        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, Key(path), TestContext.Current.CancellationToken);
        head.ETag.Trim('"').Should().EndWith("-3", "12 MiB in 5 MiB parts is three parts");

        content.TotalRead.Should().Be(PayloadSize, "the parts are slices of the one caller stream");
        content.SawZeroLengthRead.Should().BeTrue("every body-carrying call ends with the drain read");
    }

    [Fact]
    public async Task PutAsync_at_the_single_request_limit_stays_a_single_PutObject()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("exact.bin");
        var payload = Payload((int)SmallLimits.SingleRequestMax);

        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);

        var result = await adapter.PutAsync(path, content, payload.Length, new PutOptions(), CancellationToken.None);

        result.Size.Should().Be(SmallLimits.SingleRequestMax);
        result.ProviderHashKind.Should().Be("md5", "the limit itself is still one PutObject");
        result.ProviderHash.Should().Be(result.Md5);
        result.ETag!.Trim('"').Should().Be(result.Md5).And.NotContain("-");

        content.TotalRead.Should().Be(SmallLimits.SingleRequestMax);
        content.SawZeroLengthRead.Should().BeTrue();
    }

    [Fact]
    public async Task CopyAsync_and_MoveAsync_above_the_limit_use_UploadPartCopy()
    {
        await using var adapter = CreateAdapter();
        var payload = Payload(PayloadSize);

        var source = UniquePath("copy-src.bin");
        var copyTo = UniquePath("copy-dst.bin");
        var moveTo = UniquePath("move-dst.bin");

        var put = await PutAsync(adapter, source, payload);

        var copied = await adapter.CopyAsync(put.Ref, copyTo, CancellationToken.None);

        copied.Ref.Should().Be(S3Keys.ToRef(Key(copyTo)));
        (await ReadRawAsync(copyTo))!.AsSpan().SequenceEqual(payload).Should().BeTrue();
        (await ReadRawAsync(source))!.AsSpan().SequenceEqual(payload).Should().BeTrue("a copy leaves the source alone");

        var copyStat = await adapter.StatAsync(copyTo, CancellationToken.None);
        copyStat!.Size.Should().Be(PayloadSize);
        copyStat.ProviderHashKind.Should().Be("composite-etag");
        copyStat.ETag!.Trim('"').Should().EndWith("-3", "the copy is stitched from three UploadPartCopy ranges");

        // Ruling (i): the destination is a NEW composite, so the copy reports it back rather than leaving
        // Core with the source's hash — and it comes out of the CompleteMultipartUpload response the copy
        // already made, never a second HEAD.
        copied.ProviderHashKind.Should().Be("composite-etag");
        copied.ProviderHash.Should().Be(copyStat.ProviderHash);

        var moved = await adapter.MoveAsync(put.Ref, moveTo, CancellationToken.None);

        moved.Ref.Should().Be(S3Keys.ToRef(Key(moveTo)));
        moved.ProviderHashKind.Should().Be("composite-etag", "a move reports exactly what its copy reported");
        moved.ProviderHash.Should().Be(
            (await adapter.StatAsync(moveTo, CancellationToken.None))!.ProviderHash);
        (await ReadRawAsync(moveTo))!.AsSpan().SequenceEqual(payload).Should().BeTrue();
        (await ReadRawAsync(source)).Should().BeNull("a move deletes the source");
    }

    /// <summary>The gap that let the multipart-copy metadata loss through (review M9): nothing read
    /// <c>Content-Type</c> or an <c>x-amz-meta-*</c> key back off the bucket. A plain put writes both, and
    /// the raw client — never the adapter under test — must see them on the object.</summary>
    [Fact]
    public async Task PutAsync_round_trips_the_content_type_and_the_user_metadata()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("meta.bin");
        var payload = Payload(2048);

        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);
        var options = new PutOptions(
            ContentType: "application/x-psps-test",
            UserMeta: new Dictionary<string, string>(StringComparer.Ordinal) { ["psps-tag"] = "put-meta" });

        await adapter.PutAsync(path, content, payload.Length, options, CancellationToken.None);

        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, Key(path), TestContext.Current.CancellationToken);
        head.Headers.ContentType.Should().Be("application/x-psps-test");
        head.Metadata["x-amz-meta-psps-tag"].Should().Be("put-meta");
    }

    /// <summary>A copy above <see cref="S3Limits.SingleRequestMax"/> is stitched from
    /// <c>UploadPartCopy</c> ranges, which copy bytes only: the destination's content type and user
    /// metadata come from the <c>CreateMultipartUpload</c> that opened it, so the adapter has to carry
    /// them over from the source's HEAD (review I1). Without that the bucket stops being usable with any
    /// other S3 tool (ADR-0002) and no ps-ps read would ever notice.</summary>
    [Fact]
    public async Task CopyAsync_above_the_limit_preserves_the_content_type_and_the_user_metadata()
    {
        await using var adapter = CreateAdapter();
        var payload = Payload(PayloadSize);

        var source = UniquePath("meta-copy-src.bin");
        var destination = UniquePath("meta-copy-dst.bin");

        using var body = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(body);
        var options = new PutOptions(
            ContentType: "application/x-psps-test",
            UserMeta: new Dictionary<string, string>(StringComparer.Ordinal) { ["psps-tag"] = "copy-meta" });

        var put = await adapter.PutAsync(source, content, payload.Length, options, CancellationToken.None);

        await adapter.CopyAsync(put.Ref, destination, CancellationToken.None);

        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, Key(destination), TestContext.Current.CancellationToken);
        head.ContentLength.Should().Be(PayloadSize, "the copy really did go the multipart route");
        head.ETag.Trim('"').Should().EndWith("-3", "12 MiB in 5 MiB UploadPartCopy ranges is three parts");
        head.Headers.ContentType.Should().Be("application/x-psps-test");
        head.Metadata["x-amz-meta-psps-tag"].Should().Be("copy-meta");
    }

    /// <summary>The off-by-one the 12 MiB payload cannot see: 12 MiB in 5 MiB parts leaves a short final
    /// part, so a loop that mis-handled an EXACT multiple would still pass. 10 MiB is exactly two parts and
    /// no remainder — the boundary where an extra empty part (which S3 rejects) or a dropped last part would
    /// show up as an ETag that does not end in "-2".</summary>
    [Fact]
    public async Task PutAsync_of_an_exact_multiple_of_the_part_size_sends_exactly_that_many_parts()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("exact-parts.bin");
        var payload = Payload(2 * PartSize);

        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);

        var result = await adapter.PutAsync(path, content, payload.Length, new PutOptions(), CancellationToken.None);

        result.Size.Should().Be(2L * PartSize);
        result.ProviderHashKind.Should().Be("composite-etag");
        result.ProviderHash.Should().Be(CompositeETag.Compute(
        [
            MD5.HashData(payload.AsSpan(0, PartSize).ToArray()),
            MD5.HashData(payload.AsSpan(PartSize, PartSize).ToArray()),
        ]));

        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, Key(path), TestContext.Current.CancellationToken);
        head.ContentLength.Should().Be(2L * PartSize);
        head.ETag.Trim('"').Should().EndWith("-2", "10 MiB in 5 MiB parts is two parts and no remainder");

        (await ReadRawAsync(path))!.AsSpan().SequenceEqual(payload).Should().BeTrue();
        content.TotalRead.Should().Be(2L * PartSize, "no part is read twice and none is skipped");
    }

    /// <summary>The same boundary on the copy side: <c>UploadPartCopy</c> ranges are inclusive, so an
    /// exact multiple of <c>CopyPartSize</c> is where an off-by-one would either ask for a zero-length final
    /// range or drop the last byte.</summary>
    [Fact]
    public async Task CopyAsync_of_an_exact_multiple_of_the_copy_part_size_stitches_exactly_that_many_ranges()
    {
        await using var adapter = CreateAdapter();
        var payload = Payload(2 * PartSize);

        var source = UniquePath("exact-copy-src.bin");
        var destination = UniquePath("exact-copy-dst.bin");

        using var body = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(body);
        var put = await adapter.PutAsync(source, content, payload.Length, new PutOptions(), CancellationToken.None);

        var copied = await adapter.CopyAsync(put.Ref, destination, CancellationToken.None);

        var head = await fixture.RawClient.GetObjectMetadataAsync(MinioFixture.Bucket, Key(destination), TestContext.Current.CancellationToken);
        head.ContentLength.Should().Be(2L * PartSize, "every byte of the source, and no more");
        head.ETag.Trim('"').Should().EndWith("-2", "10 MiB in 5 MiB UploadPartCopy ranges is two ranges");
        copied.ProviderHash.Should().Be(head.ETag.Trim('"'));

        (await ReadRawAsync(destination))!.AsSpan().SequenceEqual(payload).Should().BeTrue();
    }

    [Fact]
    public async Task CopyAsync_below_the_limit_uses_a_single_CopyObject()
    {
        await using var adapter = CreateAdapter();
        var payload = Payload(1024);

        var source = UniquePath("small-src.bin");
        var destination = UniquePath("small-dst.bin");

        var put = await PutAsync(adapter, source, payload);
        await adapter.CopyAsync(put.Ref, destination, CancellationToken.None);

        (await ReadRawAsync(destination))!.AsSpan().SequenceEqual(payload).Should().BeTrue();

        var stat = await adapter.StatAsync(destination, CancellationToken.None);
        stat!.ProviderHashKind.Should().Be("md5", "one CopyObject leaves a plain MD5 ETag");
        stat.ProviderHash.Should().Be(Convert.ToHexStringLower(MD5.HashData(payload)));
        stat.ETag!.Trim('"').Should().NotContain("-");
    }

    [Fact]
    public async Task A_content_fault_mid_part_propagates_and_leaves_no_multipart_upload_behind()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("faulty.bin");
        var payload = Payload(PayloadSize);

        using var source = new MemoryStream(payload);

        // 7 MiB is inside part 2, so part 1 has already reached the provider when the fault happens.
        using var content = new ForwardOnlyStream(source, faultAfter: 7 << 20);

        var thrown = await Assert.ThrowsAsync<ContentFaultException>(
            () => adapter.PutAsync(path, content, payload.Length, new PutOptions(), CancellationToken.None));

        thrown.Should().BeSameAs(content.Fault, "a content-stream fault is the caller's error, not a provider error");

        (await ListUploadsAsync(Key(path))).Should().BeEmpty("the adapter aborts the multipart upload it started");

        (await ReadRawAsync(path)).Should().BeNull("a failed upload is never completed");
    }

    [Fact]
    public async Task Content_longer_than_declared_is_caught_before_the_multipart_upload_is_completed()
    {
        await using var adapter = CreateAdapter();
        var path = UniquePath("too-long.bin");
        var payload = Payload(PayloadSize + 1);

        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);

        // One byte more than declared: the drain read finds it, and it has to find it while the upload can
        // still be aborted.
        var act = () => adapter.PutAsync(path, content, PayloadSize, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("longer than the declared length");

        (await ReadRawAsync(path)).Should().BeNull("a put that reports failure must leave no object behind");
        (await ListUploadsAsync(Key(path))).Should().BeEmpty("the adapter aborts the multipart upload it started");
    }

    private static ProviderPath UniquePath(string relative) =>
        ProviderPath.Parse($"t-{Guid.NewGuid():N}/{relative}");

    private static string Key(ProviderPath path) => RootPrefix + path.Value;

    private static byte[] Payload(int size)
    {
        var bytes = new byte[size];
        for (var i = 0; i < size; i++)
        {
            bytes[i] = (byte)(i * 7);
        }

        return bytes;
    }

    private static async Task<PutResult> PutAsync(IStorageAdapter adapter, ProviderPath path, byte[] payload)
    {
        using var source = new MemoryStream(payload);
        using var content = new ForwardOnlyStream(source);
        return await adapter.PutAsync(path, content, payload.Length, new PutOptions(), CancellationToken.None);
    }

    private S3Adapter CreateAdapter()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var client = new AmazonS3Client(
            new BasicAWSCredentials(fixture.AccessKey, fixture.SecretKey),
            new AmazonS3Config
            {
                ServiceURL = fixture.Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
                UseHttp = fixture.Endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase),
                RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
                ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
                MaxErrorRetry = 0,
            });

        return new S3Adapter(client, MinioFixture.Bucket, RootPrefix, TestCapacityBytes, null, SmallLimits, S3ResilienceOptions.Default);
    }

    /// <summary>The multipart uploads still in progress at <paramref name="key"/>, straight from the raw
    /// client: an upload the adapter failed to abort would show up here.</summary>
    private async Task<IReadOnlyList<MultipartUpload>> ListUploadsAsync(string key)
    {
        var uploads = await fixture.RawClient.ListMultipartUploadsAsync(
            new ListMultipartUploadsRequest { BucketName = MinioFixture.Bucket, Prefix = key },
            TestContext.Current.CancellationToken);

        return [.. (uploads.MultipartUploads ?? []).Where(u => string.Equals(u.Key, key, StringComparison.Ordinal))];
    }

    private async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        try
        {
            using var response = await fixture.RawClient.GetObjectAsync(MinioFixture.Bucket, Key(path));
            using var buffer = new MemoryStream();
            await response.ResponseStream.CopyToAsync(buffer);
            return buffer.ToArray();
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "NoSuchKey" or "NotFound")
        {
            return null;
        }
    }

    /// <summary>The kind of exception a caller's content stream throws — a client disconnect, say. Distinct
    /// so the test can prove the very instance came back out of <c>PutAsync</c>.</summary>
    private sealed class ContentFaultException(string message) : Exception(message);

    /// <summary>What Core hands the adapter: an HTTP request body. It cannot seek, has no length, and is
    /// read exactly once — so the multipart branch has to slice it in place rather than rewind it. Records
    /// what was taken from it, and whether it was read to end of stream (the drain read the adapter owes
    /// every body-carrying call).</summary>
    private sealed class ForwardOnlyStream(Stream inner, long faultAfter = -1) : Stream
    {
        public long TotalRead { get; private set; }

        public bool SawZeroLengthRead { get; private set; }

        public ContentFaultException Fault { get; } = new("the caller's content stream failed");

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            var allowed = Allowance(buffer.Length);
            return Observe(inner.Read(buffer[..allowed]));
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var allowed = Allowance(buffer.Length);
            return Observe(await inner.ReadAsync(buffer[..allowed], cancellationToken).ConfigureAwait(false));
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <summary>Stops short of the fault position so the fault lands on its own read, mid-part.</summary>
        private int Allowance(int requested)
        {
            if (faultAfter < 0)
            {
                return requested;
            }

            if (TotalRead >= faultAfter)
            {
                throw Fault;
            }

            return (int)Math.Min(requested, faultAfter - TotalRead);
        }

        private int Observe(int read)
        {
            if (read <= 0)
            {
                SawZeroLengthRead = true;
                return 0;
            }

            TotalRead += read;
            return read;
        }
    }
}

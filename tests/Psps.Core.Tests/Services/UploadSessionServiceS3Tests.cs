using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

/// <summary>S3 multipart sessions over the same <c>uploads</c> row as the REST ones (DS §6.2, contracts
/// "Multipart on the S3 surface"): the opaque upload id, the kind-aware part rules (no fixed part size, a
/// 10000 part-number ceiling, 5 GiB per part, <c>EntityTooSmall</c> only at complete time) and the user
/// metadata that rides from create to the committed node.</summary>
public sealed class UploadSessionServiceS3Tests
{
    private const string FilePath = "/vol/dir/file.bin";
    private const string ProviderFilePath = "vol/dir/file.bin";
    private const long MiB = 1024L * 1024L;

    private static BeginUploadRequest S3Request(
        string? contentType = null,
        IReadOnlyDictionary<string, string>? userMeta = null,
        string path = FilePath) =>
        new(
            VirtualPath.Parse(path),
            Size: null,
            ExpectedSha256: null,
            contentType,
            Mtime: null,
            PartitionOverride: null,
            Overwrite: true,
            ApiKeyId: "k_test",
            Kind: UploadSessionService.KindS3,
            UserMeta: userMeta);

    private static ServiceTestHarness NewHarness(out Psps.Core.Domain.Partition partition, long partBufferBytes = 100 * MiB)
    {
        var harness = new ServiceTestHarness();

        // An S3 session ignores upload.partSize entirely; a non-trivial value here proves it.
        harness.Settings.Current.Upload.PartSize = 8 * MiB;
        harness.Settings.Current.Upload.PartBufferBytes = partBufferBytes;
        partition = harness.AddPartition("p1");
        return harness;
    }

    private static Task<PartOutcome> WriteAsync(UploadSessionService sessions, string uploadId, int partNumber, byte[] data) =>
        sessions.WritePartAsync(uploadId, partNumber, new MemoryStream(data), data.Length, TestContext.Current.CancellationToken);

    /// <summary>Deterministic filler: the tests hash megabytes, and only the bytes' distinctness matters.</summary>
    private static byte[] Block(int size, byte seed)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i++)
        {
            data[i] = (byte)(seed + i);
        }

        return data;
    }

    [Fact]
    public async Task An_s3_session_gets_an_opaque_url_safe_upload_id_that_can_be_looked_up()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;
        var meta = new Dictionary<string, string> { ["colour"] = "blue" };

        var begun = await harness.Sessions.BeginAsync(S3Request("text/plain", meta), ct);

        begun.Kind.Should().Be("s3");
        begun.PartSize.Should().Be(0, "an S3 session has no fixed part size");
        begun.ContentType.Should().Be("text/plain");
        begun.UserMeta.Should().BeEquivalentTo(meta);
        begun.CreatedAt.Should().Be(harness.Clock.UtcNow);
        begun.S3UploadId.Should().NotBeNullOrEmpty();
        begun.S3UploadId.Should().MatchRegex("^[A-Za-z0-9_-]+$", "the id travels in a URL query string");

        var found = await harness.Sessions.GetByS3UploadIdAsync(begun.S3UploadId!, ct);
        found.UploadId.Should().Be(begun.UploadId);
        found.S3UploadId.Should().Be(begun.S3UploadId);
        found.UserMeta.Should().BeEquivalentTo(meta);

        // Two sessions never collide, and an id nobody handed out is simply not there.
        var second = await harness.Sessions.BeginAsync(S3Request(path: "/vol/dir/other.bin"), ct);
        second.S3UploadId.Should().NotBe(begun.S3UploadId);

        var missing = () => harness.Sessions.GetByS3UploadIdAsync("nope", ct);
        await missing.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>M12 Task 6c: a base64url id starts with '-' one time in 64, and the aws CLI then reads
    /// <c>--upload-id -Ab…</c> as a missing argument. A new id starts with a letter or digit, keeps the
    /// base64url alphabet, never shrinks below the 24 random bytes (32 characters) it always had, and is
    /// carried unchanged by a URL query string.</summary>
    [Fact]
    public void A_new_s3_upload_id_never_starts_with_a_dash_or_an_underscore()
    {
        var ids = Enumerable.Range(0, 10_000).Select(_ => UploadSessionService.NewS3UploadId()).ToList();

        ids.Should().OnlyContain(id => char.IsAsciiLetterOrDigit(id[0]), "an id is a plain token, never an option");
        ids.Should().OnlyContain(id => id.Length >= 32 && id.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_'));
        ids.Should().OnlyContain(id => Uri.EscapeDataString(id) == id, "the id travels in a URL query string as is");
        ids.Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task An_s3_upload_id_round_trips_through_begin_and_lookup_whatever_its_first_character()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        // Enough sessions that a generator still handing out '-' or '_' first would show it (1 - (62/64)^200
        // ≈ 99.8%), each found again by the id it was given.
        for (var i = 0; i < 200; i++)
        {
            var begun = await harness.Sessions.BeginAsync(S3Request(path: $"/vol/ids/file-{i}.bin"), ct);
            char.IsAsciiLetterOrDigit(begun.S3UploadId![0]).Should().BeTrue(begun.S3UploadId);
            (await harness.Sessions.GetByS3UploadIdAsync(begun.S3UploadId, ct)).UploadId.Should().Be(begun.UploadId);
        }
    }

    [Fact]
    public async Task A_rest_session_still_has_no_s3_upload_id_and_keeps_the_configured_part_size()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(
            new BeginUploadRequest(
                VirtualPath.Parse(FilePath), 4, null, null, null, null, Overwrite: false, "k_test", UploadSessionService.KindRest),
            ct);

        begun.Kind.Should().Be("rest");
        begun.S3UploadId.Should().BeNull();
        begun.PartSize.Should().Be(8 * MiB);
        begun.UserMeta.Should().BeNull();
    }

    [Fact]
    public async Task Uneven_parts_complete_with_the_composite_etag_over_the_recorded_md5s()
    {
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);
        var ct = TestContext.Current.CancellationToken;
        var meta = new Dictionary<string, string> { ["origin"] = "s3" };

        byte[] one = Block((int)(6 * MiB), 1);
        byte[] two = Block((int)(6 * MiB), 2);
        byte[] three = Block((int)MiB, 3);

        var begun = await harness.Sessions.BeginAsync(S3Request("application/octet-stream", meta), ct);

        var first = await WriteAsync(harness.Sessions, begun.UploadId, 1, one);
        first.Buffered.Should().BeFalse();
        first.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(one)), "UploadPart answers with the part ETag");
        (await WriteAsync(harness.Sessions, begun.UploadId, 2, two)).Md5
            .Should().Be(Convert.ToHexStringLower(MD5.HashData(two)));
        (await WriteAsync(harness.Sessions, begun.UploadId, 3, three)).Md5
            .Should().Be(Convert.ToHexStringLower(MD5.HashData(three)));

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        var expected = CompositeETag.Quote(CompositeETag.Compute(
            [MD5.HashData(one), MD5.HashData(two), MD5.HashData(three)]));
        outcome.Node.Blob!.ETag.Should().Be(expected);
        outcome.Node.Blob.ETag.Should().EndWith("-3\"");

        byte[] whole = [.. one, .. two, .. three];
        outcome.Node.Blob.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(whole)));
        adapter.Objects[ProviderFilePath].Should().Equal(whole);

        // The metadata the create carried reaches the committed node (contracts: CompleteAsync hands the
        // session's user meta to the committer instead of null).
        outcome.Node.Node.ContentType.Should().Be("application/octet-stream");
        JsonSerializer.Deserialize<Dictionary<string, string>>(outcome.Node.Node.UserMetaJson!)
            .Should().BeEquivalentTo(meta);
    }

    [Fact]
    public async Task An_early_part_is_buffered_and_drains_behind_the_one_it_waited_for()
    {
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);
        var ct = TestContext.Current.CancellationToken;

        byte[] one = Block((int)(5 * MiB), 7);
        byte[] two = Block((int)(5 * MiB), 9);

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);

        var second = await WriteAsync(harness.Sessions, begun.UploadId, 2, two);
        second.Buffered.Should().BeTrue();
        second.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(two)), "a buffered part is answered with its ETag too");

        var first = await WriteAsync(harness.Sessions, begun.UploadId, 1, one);
        first.Buffered.Should().BeFalse();
        first.NextPart.Should().Be(3);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        byte[] whole = [.. one, .. two];
        outcome.Node.Blob!.ETag.Should().Be(CompositeETag.Quote(CompositeETag.Compute([MD5.HashData(one), MD5.HashData(two)])));
        adapter.Objects[ProviderFilePath].Should().Equal(whole);
    }

    [Fact]
    public async Task A_short_part_is_accepted_when_it_arrives_and_refused_only_at_complete()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        byte[] one = Block((int)MiB, 4);
        byte[] two = Block((int)(6 * MiB), 5);

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);

        // The 1 MiB part may legitimately be the last one, so it is taken at write time.
        (await WriteAsync(harness.Sessions, begun.UploadId, 1, one)).Buffered.Should().BeFalse();
        await WriteAsync(harness.Sessions, begun.UploadId, 2, two);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        var thrown = (await act.Should().ThrowAsync<ValidationException>()).Which;
        thrown.Message.Should().StartWith("EntityTooSmall");

        // The client can still abort (or resend) — the session is left open.
        var status = await harness.Sessions.GetAsync(begun.UploadId, ct);
        status.NextPart.Should().Be(3);
        harness.Index.Uploads.Should().ContainKey(begun.UploadId);
    }

    [Fact]
    public async Task The_last_part_may_be_short_however_small_it_is()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        byte[] one = Block((int)(5 * MiB), 11);
        byte[] two = "tail"u8.ToArray();

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, one);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, two);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        outcome.Node.Node.Size.Should().Be(one.Length + two.Length);
    }

    [Fact]
    public async Task A_single_short_part_completes_on_its_own()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;
        byte[] only = "small"u8.ToArray();

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, only);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        outcome.Node.Blob!.ETag.Should().Be($"\"{Convert.ToHexStringLower(MD5.HashData(only))}\"");
    }

    [Fact]
    public async Task A_part_over_five_gibibytes_is_refused_as_entity_too_large()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);

        // Length only: the rule is decided from Content-Length, so nothing is ever read or allocated.
        var oversize = new LengthOnlyStream(UploadSessionService.S3MaxPartSize + 1);
        var act = () => harness.Sessions.WritePartAsync(begun.UploadId, 1, oversize, oversize.Length, ct);

        var thrown = (await act.Should().ThrowAsync<ValidationException>()).Which;
        thrown.Message.Should().StartWith("EntityTooLarge");
        oversize.ReadCalls.Should().Be(0, "an oversize part is refused before its body is touched");
    }

    [Fact]
    public async Task A_part_number_past_ten_thousand_is_refused()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(S3Request(), ct);

        var beyond = () => WriteAsync(harness.Sessions, begun.UploadId, 10_001, "x"u8.ToArray());
        var zero = () => WriteAsync(harness.Sessions, begun.UploadId, 0, "x"u8.ToArray());

        await beyond.Should().ThrowAsync<ValidationException>();
        await zero.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task ListAllAsync_reports_the_kind_and_the_s3_upload_id()
    {
        using var harness = NewHarness(out _);
        var ct = TestContext.Current.CancellationToken;

        var s3 = await harness.Sessions.BeginAsync(S3Request(), ct);
        var rest = await harness.Sessions.BeginAsync(
            new BeginUploadRequest(
                VirtualPath.Parse("/vol/dir/rest.bin"), 4, null, null, null, null, Overwrite: false, "k_test", UploadSessionService.KindRest),
            ct);

        var all = await harness.Sessions.ListAllAsync(ct);

        all.Should().HaveCount(2);
        all.Single(u => u.Kind == "s3").UploadId.Should().Be(s3.UploadId);
        all.Single(u => u.Kind == "s3").S3UploadId.Should().Be(s3.S3UploadId);
        all.Single(u => u.Kind == "rest").UploadId.Should().Be(rest.UploadId);
        all.Single(u => u.Kind == "rest").S3UploadId.Should().BeNull();
    }

    /// <summary>A body that only knows how long it claims to be. Reading it is a test failure waiting to
    /// happen, which is exactly the point: the 5 GiB rule must never touch the bytes.</summary>
    private sealed class LengthOnlyStream(long length) : Stream
    {
        public int ReadCalls { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length { get; } = length;

        public override long Position
        {
            get => 0;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ReadCalls++;
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

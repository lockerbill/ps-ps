using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Resumable uploads end to end over the in-memory fakes (DS §6.2-6.3): ordered forwarding, the
/// bounded part buffer, idempotent resends, re-hydration, expiry and the shared commit seam.</summary>
public sealed class UploadSessionServiceTests
{
    private const string FilePath = "/vol/dir/file.bin";
    private const string ProviderFilePath = "vol/dir/file.bin";

    private static BeginUploadRequest BeginRequest(
        long? size,
        string? expectedSha256 = null,
        bool overwrite = false,
        string path = FilePath) =>
        new(VirtualPath.Parse(path), size, expectedSha256, null, null, null, overwrite, "k_test", "rest");

    private static Task<PartOutcome> WriteAsync(UploadSessionService sessions, string uploadId, int partNumber, byte[] data) =>
        sessions.WritePartAsync(uploadId, partNumber, new MemoryStream(data), data.Length, TestContext.Current.CancellationToken);

    private static ServiceTestHarness NewHarness(long partSize, out Psps.Core.Domain.Partition partition)
    {
        var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = partSize;
        partition = harness.AddPartition("p1");
        return harness;
    }

    [Fact]
    public async Task Three_in_order_parts_complete_into_one_node_with_the_whole_content_hash()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        begun.NextPart.Should().Be(1);
        begun.PartSize.Should().Be(4);
        begun.DeclaredSize.Should().Be(10);
        begun.ExpiresAt.Should().Be(harness.Clock.UtcNow + harness.Settings.Current.Upload.SessionTtl);

        (await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4])).NextPart.Should().Be(2);
        (await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8])).NextPart.Should().Be(3);
        var last = await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..10]);
        last.Buffered.Should().BeFalse();
        last.BytesReceived.Should().Be(10);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Created.Should().BeTrue();
        outcome.Node.Node.Path.Should().Be(FilePath);
        outcome.Node.Node.Size.Should().Be(10);
        outcome.Node.Node.IsCanonical.Should().BeTrue();

        // The hash is the one accumulated across the parts as they were forwarded (DS §6.2), so it must equal
        // an oracle over the concatenated content.
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        outcome.Node.Blob.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(content)));
        outcome.Node.Blob.ETag.Should().Be(CompositeETag.Quote(CompositeETag.Compute(
            [MD5.HashData(content[0..4]), MD5.HashData(content[4..8]), MD5.HashData(content[8..10])])));

        adapter.Objects.Should().ContainKey(ProviderFilePath);
        adapter.Objects[ProviderFilePath].Should().Equal(content);
        adapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));

        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.UsedBytes.Should().Be(10);
        partition.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_single_part_upload_gets_a_plain_md5_etag()
    {
        using var harness = NewHarness(partSize: 16, out _);
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content);
        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Node.Blob!.ETag.Should().Be($"\"{Convert.ToHexStringLower(MD5.HashData(content))}\"");
    }

    [Fact]
    public async Task Out_of_order_parts_are_buffered_and_then_forwarded_in_order()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        var second = await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        second.Buffered.Should().BeTrue();
        second.NextPart.Should().Be(1, "nothing can be forwarded until part 1 arrives");
        second.BytesReceived.Should().Be(0);

        (await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..12])).Buffered.Should().BeTrue();
        File.Exists(harness.PartBuffer.PathFor(begun.UploadId, 3)).Should().BeTrue();

        var first = await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        first.Buffered.Should().BeFalse();
        first.NextPart.Should().Be(4, "the buffered parts drain behind the one they were waiting for");
        first.BytesReceived.Should().Be(12);

        adapter.Calls
            .Where(c => c.StartsWith("write-part ", StringComparison.Ordinal))
            .Select(c => c[c.IndexOf('#', StringComparison.Ordinal)..])
            .Should().Equal("#1", "#2", "#3");

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        adapter.Objects[ProviderFilePath].Should().Equal(content);
        Directory.Exists(System.IO.Path.Combine(harness.PartBuffer.Root, begun.UploadId)).Should().BeFalse();
    }

    [Fact]
    public async Task An_out_of_order_part_over_the_buffer_budget_is_refused_with_the_expected_next_part()
    {
        using var harness = NewHarness(partSize: 4, out _);
        harness.Settings.Current.Upload.PartBufferBytes = 0;
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        var thrown = (await act.Should().ThrowAsync<PartOutOfOrderException>()).Which;
        thrown.NextPart.Should().Be(1);
        thrown.Code.Should().Be("PartOutOfOrder");
        thrown.Details.Should().ContainKey("nextPart").WhoseValue.Should().Be(1);
    }

    [Fact]
    public async Task Re_sending_an_identical_part_is_idempotent_and_a_different_one_is_rejected()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        var resend = await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        resend.PartNumber.Should().Be(1);
        resend.NextPart.Should().Be(2, "the identical resend changed nothing");
        resend.BytesReceived.Should().Be(4);

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 1, "nope"u8.ToArray());
        (await act.Should().ThrowAsync<InvalidPartException>()).Which.Code.Should().Be("InvalidPart");
    }

    [Fact]
    public async Task Re_sending_a_buffered_part_identically_is_idempotent_and_does_not_double_count_the_budget()
    {
        using var harness = NewHarness(partSize: 4, out _);

        // Exactly one part fits in the buffer: a resend that re-reserved the budget would be refused.
        harness.Settings.Current.Upload.PartBufferBytes = 4;
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        (await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8])).Buffered.Should().BeTrue();

        var resend = await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        resend.Buffered.Should().BeTrue();
        resend.PartNumber.Should().Be(2);
        resend.NextPart.Should().Be(1, "the identical resend changed nothing");
        resend.BytesReceived.Should().Be(0);
        harness.PartBuffer.InflightBytes.Should().Be(0);

        // And the buffered part still drains behind part 1 exactly once.
        var first = await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        first.NextPart.Should().Be(3);
        first.BytesReceived.Should().Be(8);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
    }

    [Fact]
    public async Task Re_sending_a_buffered_part_with_different_content_is_rejected()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        (await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8])).Buffered.Should().BeTrue();

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, "nope"u8.ToArray());
        (await act.Should().ThrowAsync<InvalidPartException>()).Which.Code.Should().Be("InvalidPart");

        // The buffer file still holds the bytes that were accepted first.
        var buffered = await File.ReadAllBytesAsync(harness.PartBuffer.PathFor(begun.UploadId, 2), ct);
        buffered.Should().Equal(content[4..8]);
    }

    [Fact]
    public async Task Completing_with_a_part_still_missing_asks_the_client_for_it()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        (await act.Should().ThrowAsync<PartOutOfOrderException>()).Which.NextPart.Should().Be(2);
        harness.Index.Uploads.Should().ContainKey(begun.UploadId, "an incomplete upload stays resumable");
    }

    [Fact]
    public async Task Completing_with_a_buffered_part_still_waiting_asks_the_client_for_the_gap()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..12]);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        await act.Should().ThrowAsync<ValidationException>("no part has been forwarded yet");
    }

    [Fact]
    public async Task A_checksum_mismatch_removes_the_temp_object_the_row_and_the_reservation()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var wrongSha = Convert.ToHexStringLower(SHA256.HashData("something else"u8.ToArray()));
        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length, expectedSha256: wrongSha), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        await act.Should().ThrowAsync<ChecksumMismatchException>();

        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(0);
        adapter.Objects.Should().BeEmpty("the temp object goes with the failed session");
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == FilePath);
    }

    [Fact]
    public async Task A_second_service_instance_continues_an_upload_from_the_row_alone()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        // Nothing is cached in the first instance: a different process re-hydrates the provider session and
        // the running hash from the uploads row.
        var restarted = harness.NewSessionService();
        (await restarted.GetAsync(begun.UploadId, ct)).NextPart.Should().Be(2);
        await WriteAsync(restarted, begun.UploadId, 2, content[4..8]);
        await WriteAsync(restarted, begun.UploadId, 3, content[8..10]);

        var outcome = await restarted.CompleteAsync(begun.UploadId, null, ct);

        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        adapter.Objects[ProviderFilePath].Should().Equal(content);
    }

    [Fact]
    public async Task An_expired_session_is_gone_for_reads_and_for_parts()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        harness.Clock.Advance(harness.Settings.Current.Upload.SessionTtl + TimeSpan.FromMinutes(1));

        var get = () => harness.Sessions.GetAsync(begun.UploadId, ct);
        var write = () => WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        (await get.Should().ThrowAsync<UploadExpiredException>()).Which.Code.Should().Be("UploadExpired");
        await write.Should().ThrowAsync<UploadExpiredException>();
    }

    [Fact]
    public async Task Each_part_pushes_the_expiry_out()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        harness.Clock.Advance(TimeSpan.FromHours(1));
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        var status = await harness.Sessions.GetAsync(begun.UploadId, ct);
        status.ExpiresAt.Should().Be(harness.Clock.UtcNow + harness.Settings.Current.Upload.SessionTtl);
    }

    [Fact]
    public async Task AbortAsync_removes_the_row_the_object_the_buffer_files_and_the_reservation()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..12]);
        File.Exists(harness.PartBuffer.PathFor(begun.UploadId, 3)).Should().BeTrue();

        await harness.Sessions.AbortAsync(begun.UploadId, ct);

        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        adapter.Objects.Should().BeEmpty();
        Directory.Exists(System.IO.Path.Combine(harness.PartBuffer.Root, begun.UploadId)).Should().BeFalse();

        var act = () => harness.Sessions.AbortAsync(begun.UploadId, ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task A_part_that_is_not_exactly_the_part_size_is_rejected()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        var short1 = () => WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..3]);
        var beyond = () => WriteAsync(harness.Sessions, begun.UploadId, 4, content[0..4]);
        var zero = () => WriteAsync(harness.Sessions, begun.UploadId, 0, content[0..4]);

        await short1.Should().ThrowAsync<ValidationException>();
        await beyond.Should().ThrowAsync<ValidationException>();
        await zero.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task An_upload_of_unknown_size_reserves_nothing_and_ends_on_a_short_part()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(6);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(size: null), ct);
        begun.DeclaredSize.Should().BeNull();
        harness.Index.Uploads[begun.UploadId].ReservationId.Should().BeNull();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);

        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..6]);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Node.Node.Size.Should().Be(6);
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        adapter.Objects[ProviderFilePath].Should().Equal(content);
        partition.UsedBytes.Should().Be(6);
    }

    [Fact]
    public async Task Beginning_over_an_existing_file_needs_overwrite()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var ct = TestContext.Current.CancellationToken;
        await TestSupport.UploadAsync(harness, FilePath, "already here"u8.ToArray());

        var act = () => harness.Sessions.BeginAsync(BeginRequest(size: 4), ct);
        await act.Should().ThrowAsync<AlreadyExistsException>();

        var begun = await harness.Sessions.BeginAsync(BeginRequest(size: 4, overwrite: true), ct);
        begun.UploadId.Should().StartWith("u_");
    }

    [Fact]
    public async Task Begin_falls_back_when_the_first_candidates_provider_session_cannot_be_opened()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "begin-upload" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2"));
        harness.Settings.Current.Upload.PartSize = 4;
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(size: 4), ct);

        harness.Index.Uploads.Should().ContainSingle()
            .Which.Value.PartitionId.Should().Be(partition2.Id, "the rejected candidate's session is never persisted");
        adapter1.Objects.Should().BeEmpty();
        partition1.ReservedBytes.Should().Be(0);
        partition2.ReservedBytes.Should().Be(4);
        begun.UploadId.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task CleanupExpiredAsync_aborts_the_sessions_whose_ttl_has_run_out_and_leaves_the_rest()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var ct = TestContext.Current.CancellationToken;

        var stale = await harness.Sessions.BeginAsync(BeginRequest(size: 4, path: "/vol/dir/stale.bin"), ct);
        harness.Clock.Advance(harness.Settings.Current.Upload.SessionTtl + TimeSpan.FromMinutes(1));
        var fresh = await harness.Sessions.BeginAsync(BeginRequest(size: 4, path: "/vol/dir/fresh.bin"), ct);

        var removed = await harness.Sessions.CleanupExpiredAsync(ct);

        removed.Should().Be(1);
        harness.Index.Uploads.Keys.Should().Equal(fresh.UploadId);
        harness.Index.Reservations.Values.Should().ContainSingle().Which.OwnerId.Should().Be(fresh.UploadId);
        partition.ReservedBytes.Should().Be(4);
        adapter.Objects.Keys.Should().NotContain(k => k.Contains("stale", StringComparison.Ordinal));

        (await harness.Sessions.CleanupExpiredAsync(ct)).Should().Be(0);
    }

    [Fact]
    public async Task A_session_begun_without_overwrite_refuses_a_file_that_appeared_while_it_was_in_flight()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        // Someone else put a different file at the path between begin and complete.
        await TestSupport.UploadAsync(harness, FilePath, "squatter"u8.ToArray());
        var squatter = harness.Index.Nodes.Values.Single(n => n.Path == FilePath);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        await act.Should().ThrowAsync<AlreadyExistsException>();

        harness.Index.Nodes.Values.Single(n => n.Path == FilePath).BlobId.Should().Be(squatter.BlobId, "the squatter is untouched");
        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        adapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_session_begun_with_overwrite_replaces_a_file_that_appeared_while_it_was_in_flight()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length, overwrite: true), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        await TestSupport.UploadAsync(harness, FilePath, "squatter"u8.ToArray());

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Created.Should().BeFalse();
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        adapter.Objects[ProviderFilePath].Should().Equal(content);

        // The squatter went to the trash rather than being destroyed (FS §7), so its bytes still count.
        partition.UsedBytes.Should().Be(content.Length + "squatter"u8.ToArray().Length);
    }

    [Fact]
    public async Task A_failed_commit_tears_the_session_down_instead_of_leaving_a_zombie_row()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length, overwrite: true), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..12]);
        Directory.Exists(System.IO.Path.Combine(harness.PartBuffer.Root, begun.UploadId)).Should().BeTrue();

        // A folder now sits where the file was going: the committer refuses, and the temp object is gone with
        // it, so the session can never be completed and must not be left behind.
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse(FilePath), ct);

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        await act.Should().ThrowAsync<ConflictException>();

        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        Directory.Exists(System.IO.Path.Combine(harness.PartBuffer.Root, begun.UploadId)).Should().BeFalse();

        var get = () => harness.Sessions.GetAsync(begun.UploadId, ct);
        await get.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task A_provider_that_no_longer_matches_the_recorded_state_abandons_the_upload()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        // The provider holds FEWER bytes than the row says were forwarded. Unlike the crash window of DS §6.2
        // (provider ahead of the row, rewound on resume) this is unrecoverable: the running hash already
        // covers bytes the object no longer has, and nothing can put them back.
        adapter.OverwriteObjectBytes(ProviderPath.Parse(harness.Index.Uploads[begun.UploadId].TempPath), [1, 2, 3]);

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        (await act.Should().ThrowAsync<UploadCorruptedException>()).Which.Code.Should().Be("UploadCorrupted");
        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        adapter.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task A_crash_between_a_part_reaching_the_provider_and_its_row_commit_costs_only_that_part()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(12);
        // Deliberately different bytes for the part that never got recorded, so the resend below can only
        // pass if it really replaced what the provider already held.
        var unrecorded = content[4..8].Select(b => (byte)~b).ToArray();
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        // The real DS §6.2 crash window, driven rather than injected: part 2 reaches the provider (the
        // adapter call is deliberately outside the transaction) and the process then dies before the
        // upload_parts / uploads transaction commits.
        harness.Index.ThrowOnNextTransaction = new InvalidOperationException("the process died here");
        var crashed = () => WriteAsync(harness.Sessions, begun.UploadId, 2, unrecorded);
        await crashed.Should().ThrowAsync<InvalidOperationException>();

        var row = harness.Index.Uploads[begun.UploadId];
        row.NextPart.Should().Be(2, "the row never learned about part 2");
        row.BytesReceived.Should().Be(4);
        adapter.Objects[row.TempPath].Should().HaveCount(8, "but the provider did");

        // Restart: a fresh service over the same index and adapters, i.e. what the next process sees. ADR-0017
        // is closed by IUploadSession.RewindAsync: ResumeAsync rewinds the provider session back to the row's
        // bytes_received, the unrecorded part is discarded, and the client simply re-sends part 2.
        var restarted = harness.NewSessionService();
        (await WriteAsync(restarted, begun.UploadId, 2, content[4..8])).NextPart.Should().Be(3);
        (await WriteAsync(restarted, begun.UploadId, 3, content[8..12])).BytesReceived.Should().Be(12);

        var outcome = await restarted.CompleteAsync(begun.UploadId, null, ct);

        // The running hash never saw the discarded bytes, so it is the hash of the content the client sent.
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        outcome.Node.Node.Size.Should().Be(12);
        adapter.Objects[ProviderFilePath].Should().Equal(content);
        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(12);
    }

    [Fact]
    public async Task A_completed_object_whose_size_disagrees_with_the_forwarded_bytes_abandons_the_upload()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        adapter.CompletedSizeOverride = 7;

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        (await act.Should().ThrowAsync<UploadCorruptedException>())
            .Which.Message.Should().Contain("7 bytes but 8 were forwarded");

        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(0);
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == FilePath);
    }

    [Fact]
    public async Task A_buffer_write_that_cannot_even_create_its_directory_gives_the_budget_back()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var content = RandomNumberGenerator.GetBytes(12);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        // A file where the partbuf directory should be: every CreatePathFor below now fails.
        Directory.CreateDirectory(harness.DataDir);
        await File.WriteAllTextAsync(harness.PartBuffer.Root, "not a directory", ct);

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        await act.Should().ThrowAsync<IOException>();

        harness.PartBuffer.InflightBytes.Should().Be(0, "the reservation must not leak when the write never started");
        (await harness.PartBuffer.TryReserveAsync(harness.Settings.Current.Upload.PartBufferBytes, ct))
            .Should().BeTrue("the whole budget is available again");
    }

    [Fact]
    public async Task A_provider_that_is_merely_unavailable_leaves_the_session_resumable()
    {
        var inner = new InMemoryAdapter();
        var flaky = new FlakyResumeAdapter(inner);
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", flaky));
        harness.Settings.Current.Upload.PartSize = 4;
        var partition = harness.AddPartition("p1");
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        flaky.ResumeFault = new StorageUnavailableException("fake", "provider is down");
        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        // A provider outage says nothing about the recorded state, so it must not destroy the session the
        // way a genuine state mismatch does — the HTTP layer maps this to 503 and the client retries.
        await act.Should().ThrowAsync<StorageUnavailableException>();

        harness.Index.Uploads.Should().ContainKey(begun.UploadId);
        harness.Index.Reservations.Values.Should().ContainSingle().Which.OwnerId.Should().Be(begun.UploadId);
        partition.ReservedBytes.Should().Be(content.Length);
        (await harness.Sessions.GetAsync(begun.UploadId, ct)).NextPart.Should().Be(2);

        flaky.ResumeFault = null;
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        inner.Objects[ProviderFilePath].Should().Equal(content);
    }

    [Theory]
    [InlineData("auth")]
    [InlineData("rate-limited")]
    [InlineData("quota")]
    public async Task Transient_provider_faults_on_resume_never_abandon_the_session(string kind)
    {
        var inner = new InMemoryAdapter();
        var flaky = new FlakyResumeAdapter(inner);
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", flaky));
        harness.Settings.Current.Upload.PartSize = 4;
        harness.AddPartition("p1");
        var content = RandomNumberGenerator.GetBytes(8);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);

        flaky.ResumeFault = kind switch
        {
            "auth" => new StorageAuthException("fake", "token expired"),
            "rate-limited" => new StorageRateLimitedException("fake", "slow down"),
            _ => new StorageQuotaExceededException("fake", "account is full"),
        };

        var act = () => WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);

        await act.Should().ThrowAsync<StorageException>();
        harness.Index.Uploads.Should().ContainKey(begun.UploadId);
        harness.Index.Reservations.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Tearing_down_a_corrupted_session_ignores_the_callers_cancellation()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(12);

        using var cts = new CancellationTokenSource();
        var ct = cts.Token;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..12]);
        var bufferDirectory = System.IO.Path.Combine(harness.PartBuffer.Root, begun.UploadId);
        Directory.Exists(bufferDirectory).Should().BeTrue();

        // The client hangs up in the middle of the complete, just as the provider turns out to disagree
        // about the size: the teardown still has to run.
        adapter.CompletedSizeOverride = 11;
        adapter.ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "complete-upload", StringComparison.Ordinal))
            {
                cts.Cancel();
            }

            return null;
        };

        var act = () => harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        await act.Should().ThrowAsync<UploadCorruptedException>();
        harness.Index.Uploads.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        Directory.Exists(bufferDirectory).Should().BeFalse();
    }

    [Fact]
    public async Task ListForKeyAsync_returns_only_that_keys_uploads_and_GetAsync_404s_on_an_unknown_id()
    {
        using var harness = NewHarness(partSize: 4, out _);
        var ct = TestContext.Current.CancellationToken;

        var mine = await harness.Sessions.BeginAsync(BeginRequest(size: 4), ct);
        var other = await harness.Sessions.BeginAsync(
            new BeginUploadRequest(VirtualPath.Parse("/vol/dir/other.bin"), 4, null, null, null, null, false, "k_other", "rest"),
            ct);

        (await harness.Sessions.ListForKeyAsync("k_test", ct)).Select(s => s.UploadId).Should().Equal(mine.UploadId);
        (await harness.Sessions.ListForKeyAsync("k_other", ct)).Select(s => s.UploadId).Should().Equal(other.UploadId);

        var act = () => harness.Sessions.GetAsync("u_missing", ct);
        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The resumable path shares the commit seam, so a session whose content already exists ends as
    /// a reference too: nothing new is stored and the temp object is gone (DS §6.2 -> §6.1 step 9).</summary>
    [Fact]
    public async Task Complete_of_content_that_already_exists_creates_a_reference_and_deletes_the_temp()
    {
        using var harness = NewHarness(partSize: 4, out var partition);
        harness.EnableDedup();
        var adapter = harness.AdapterFor(partition);
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/dir/original.bin", content);

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);
        await WriteAsync(harness.Sessions, begun.UploadId, 1, content[0..4]);
        await WriteAsync(harness.Sessions, begun.UploadId, 2, content[4..8]);
        await WriteAsync(harness.Sessions, begun.UploadId, 3, content[8..10]);

        var outcome = await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);

        outcome.Created.Should().BeTrue();
        outcome.Node.Node.Path.Should().Be(FilePath);
        outcome.Node.Node.IsCanonical.Should().BeFalse();
        outcome.Node.Blob!.Id.Should().Be(canonical.Node.Blob!.Id);
        outcome.Node.Blob.RefCount.Should().Be(2);

        partition.UsedBytes.Should().Be(content.Length, "a reference stores no new bytes");
        partition.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        harness.Index.Uploads.Should().BeEmpty();
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/dir/original.bin");
    }
    /// <summary>An <see cref="InMemoryAdapter"/> whose <see cref="ResumeUploadAsync"/> can be made to fail
    /// with a chosen provider error, so a test can tell a transient provider fault apart from the state
    /// mismatch the fake itself raises.</summary>
    private sealed class FlakyResumeAdapter(InMemoryAdapter inner) : IStorageAdapter
    {
        public Exception? ResumeFault { get; set; }

        public AdapterCapabilities Capabilities => inner.Capabilities;

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => inner.CheckHealthAsync(ct);

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => inner.GetQuotaAsync(ct);

        public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) => inner.StatAsync(path, ct);

        public IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct) =>
            inner.ListAsync(prefix, recursive, ct);

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
            inner.OpenReadAsync(@ref, range, ct);

        public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
            inner.PutAsync(path, content, length, options, ct);

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
            inner.BeginUploadAsync(path, totalLength, options, ct);

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
            ResumeFault is null ? inner.ResumeUploadAsync(serializedState, ct) : throw ResumeFault;

        public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) => inner.MoveAsync(@ref, to, ct);

        public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) => inner.CopyAsync(@ref, to, ct);

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => inner.DeleteAsync(@ref, ct);

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => inner.EnsureFolderAsync(folder, ct);

        public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct) => inner.DeleteFolderIfEmptyAsync(folder, ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

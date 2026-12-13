using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class UploadServiceTests
{
    [Fact]
    public async Task PutAsync_writes_to_a_temp_object_then_moves_it_into_place()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "hello world"u8.ToArray();

        var outcome = await TestSupport.UploadAsync(harness, "/vol/dir/file.txt", content);

        outcome.Created.Should().BeTrue();
        outcome.Node.Node.Path.Should().Be("/vol/dir/file.txt");
        outcome.Node.Node.Size.Should().Be(content.Length);
        outcome.Node.Node.ContentType.Should().Be("application/octet-stream");
        outcome.Node.Node.IsCanonical.Should().BeTrue();
        outcome.Node.Node.Kind.Should().Be(NodeKind.File);

        outcome.Node.Blob.Should().NotBeNull();
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        outcome.Node.Blob.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(content)));
        outcome.Node.Blob.ETag.Should().Be($"\"{outcome.Node.Blob.Md5}\"");
        outcome.Node.Blob.PartitionId.Should().Be(partition.Id);

        partition.UsedBytes.Should().Be(content.Length);

        var putCall = adapter.Calls.Should().ContainSingle(c => c.StartsWith("put vol/dir/.psps-upload-", StringComparison.Ordinal)).Subject;
        var moveCall = adapter.Calls.Should().ContainSingle(c => c.StartsWith("move vol/dir/.psps-upload-", StringComparison.Ordinal)).Subject;
        adapter.Calls.IndexOf(putCall).Should().BeLessThan(adapter.Calls.IndexOf(moveCall));
        moveCall.Should().EndWith("-> vol/dir/file.txt");
        adapter.Objects.Should().ContainKey("vol/dir/file.txt");
        adapter.Objects.Should().NotContainKey(putCall["put ".Length..]);
    }

    [Fact]
    public async Task PutAsync_rejects_a_file_at_the_root_or_volume_level()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var rootAct = () => TestSupport.UploadAsync(harness, "/", "x"u8.ToArray());
        var volumeAct = () => TestSupport.UploadAsync(harness, "/vol", "x"u8.ToArray());

        // "/" parses to VirtualPath.Root; Parse("/vol") is volume-depth (1) — both must be rejected before
        // any adapter/index work happens.
        (await volumeAct.Should().ThrowAsync<InvalidPathException>()).Which.Reason.Should().Be("FileAtRoot");
        await rootAct.Should().ThrowAsync<InvalidPathException>();
    }

    [Fact]
    public async Task PutAsync_with_FailIfExists_throws_PreconditionFailed_when_a_live_node_exists()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "one"u8.ToArray());

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "two"u8.ToArray(), failIfExists: true);

        await act.Should().ThrowAsync<PreconditionFailedException>();
    }

    [Fact]
    public async Task PutAsync_throws_Conflict_when_the_path_is_an_existing_folder()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        var act = () => TestSupport.UploadAsync(harness, "/vol/dir", "x"u8.ToArray());

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task PutAsync_overwrite_trashes_the_previous_content_before_the_new_object_lands()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "one two three"u8.ToArray());
        adapter.Calls.Clear();

        var second = await TestSupport.UploadAsync(harness, "/vol/file.txt", "four"u8.ToArray());

        second.Created.Should().BeFalse("the path already had a live node");
        second.Node.Node.Id.Should().NotBe(first.Node.Node.Id, "the previous node keeps its own row in the trash");
        second.Node.Node.Size.Should().Be(4);
        adapter.Objects["vol/file.txt"].Should().Equal("four"u8.ToArray());

        // FS §7: the previous content is in the trash, its bytes still count, and both blob rows survive.
        var trashSlot = $".psps-trash/{first.Node.Node.Id}/file.txt";
        adapter.Objects[trashSlot].Should().Equal("one two three"u8.ToArray());
        harness.Index.Nodes[first.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Nodes[first.Node.Node.Id].TrashReason.Should().Be(TrashReasons.Overwrite);
        harness.Index.Blobs.Should().ContainKey(first.Node.Blob!.Id);
        harness.Index.Blobs.Should().ContainKey(second.Node.Blob!.Id);
        partition.UsedBytes.Should().Be("one two three"u8.ToArray().Length + 4);

        // Nothing is ever deleted from the provider, and the trash move strictly precedes the new object's
        // move into place — which is what makes an overwrite crash-safe.
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        var trashIndex = adapter.Calls.IndexOf($"move vol/file.txt -> {trashSlot}");
        var finalIndex = adapter.Calls.FindLastIndex(c => c.EndsWith("-> vol/file.txt", StringComparison.Ordinal));
        trashIndex.Should().BeGreaterThanOrEqualTo(0);
        finalIndex.Should().BeGreaterThan(trashIndex);
    }

    [Fact]
    public async Task PutAsync_overwrite_across_partitions_trashes_the_old_object_on_its_own_partition()
    {
        var sharedLog = new List<string>();
        var adapter1 = new InMemoryAdapter { SharedCallLog = sharedLog };
        var adapter2 = new InMemoryAdapter { SharedCallLog = sharedLog };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        var partition1 = harness.AddPartition("p1", provider: "fake1");
        var partition2 = harness.AddPartition("p2", provider: "fake2");

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "one two three"u8.ToArray(), partitionOverride: "p1");
        var oldRef = first.Node.Blob!.ProviderRef;

        // Isolate the overwrite upload's own calls: the setup upload above already recorded a "move" of its
        // own into the shared log, which would otherwise make any "some move happened before some delete"
        // check trivially true regardless of whether THIS upload's move/delete are correctly ordered.
        sharedLog.Clear();

        var second = await TestSupport.UploadAsync(harness, "/vol/file.txt", "four"u8.ToArray(), partitionOverride: "p2");

        var trashSlot = $".psps-trash/{first.Node.Node.Id}/file.txt";

        second.Node.Blob!.PartitionId.Should().Be(partition2.Id);
        sharedLog.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        adapter1.Objects.Should().NotContainKey(oldRef);
        adapter1.Objects[trashSlot].Should().Equal("one two three"u8.ToArray());
        harness.Index.Blobs.Should().ContainKey(first.Node.Blob.Id);
        harness.Index.Nodes[first.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        partition1.UsedBytes.Should().Be("one two three"u8.ToArray().Length, "trashed bytes still count (FS §7)");
        partition2.UsedBytes.Should().Be(4);

        // The old content is safely in the trash on partition1 BEFORE the new content lands on partition2,
        // so a failure between the two can never destroy it.
        var trashIndex = sharedLog.FindIndex(c => c == $"move {oldRef} -> {trashSlot}");
        var moveIndex = sharedLog.FindIndex(c => c.StartsWith("move ", StringComparison.Ordinal) && c.EndsWith("-> vol/file.txt", StringComparison.Ordinal));
        trashIndex.Should().BeGreaterThanOrEqualTo(0);
        moveIndex.Should().BeGreaterThan(trashIndex);
    }

    [Fact]
    public async Task PutAsync_overwrite_whose_move_throws_leaves_the_previous_content_in_the_trash()
    {
        var adapter1 = new InMemoryAdapter();
        var adapter2 = new InMemoryAdapter();
        adapter2.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        harness.AddPartition("p1", provider: "fake1");
        harness.AddPartition("p2", provider: "fake2");

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "one two three"u8.ToArray(), partitionOverride: "p1");
        var oldRef = first.Node.Blob!.ProviderRef;

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "four"u8.ToArray(), partitionOverride: "p2");

        await act.Should().ThrowAsync<IOException>();

        // DS §6.1: step 8 (trash) runs before step 10 (move into place), so a move that fails afterwards
        // leaves the path empty and the previous content recoverable from the trash — never destroyed.
        adapter1.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        adapter1.Objects.Should().NotContainKey(oldRef);
        adapter1.Objects[$".psps-trash/{first.Node.Node.Id}/file.txt"].Should().Equal("one two three"u8.ToArray());
        harness.Index.Blobs.Should().ContainKey(first.Node.Blob!.Id);
        var node = harness.Index.Nodes[first.Node.Node.Id];
        node.State.Should().Be(NodeState.Trashed);
        node.BlobId.Should().Be(first.Node.Blob.Id);
    }

    [Fact]
    public async Task PutAsync_checksum_mismatch_deletes_the_temp_object_and_records_nothing()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray(), expectedSha256: new string('0', 64));

        await act.Should().ThrowAsync<ChecksumMismatchException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.Index.Blobs.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    /// <summary>C1: the MD5 the client declared is checked on the way in, exactly as the SHA-256 is, so a
    /// mismatch never reaches the commit — nothing is written, nothing is deleted, and (see the overwrite
    /// test below) whatever was already at the path is still there.</summary>
    [Fact]
    public async Task PutAsync_md5_mismatch_deletes_the_temp_object_and_records_nothing()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var act = () => TestSupport.UploadAsync(
            harness, "/vol/file.txt", "hello"u8.ToArray(), expectedMd5: new string('0', 32));

        await act.Should().ThrowAsync<ChecksumMismatchException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.Index.Blobs.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    /// <summary>C1, the case that made it critical: a rejected overwrite must leave the previous content
    /// readable. The MD5 is verified before the commit, so the existing node keeps its blob and no provider
    /// object is deleted.</summary>
    [Fact]
    public async Task PutAsync_md5_mismatch_on_an_overwrite_leaves_the_previous_object_in_place()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "original"u8.ToArray());
        var blobId = first.Node.Blob!.Id;
        var providerRef = first.Node.Blob.ProviderRef;

        var act = () => TestSupport.UploadAsync(
            harness, "/vol/file.txt", "replacement"u8.ToArray(), expectedMd5: new string('0', 32));

        await act.Should().ThrowAsync<ChecksumMismatchException>();

        harness.Index.Nodes[first.Node.Node.Id].BlobId.Should().Be(blobId);
        harness.Index.Blobs.Should().ContainKey(blobId);
        adapter.Objects.Should().ContainKey(providerRef);
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal) && c.Contains(providerRef, StringComparison.Ordinal));
    }

    [Fact]
    public async Task PutAsync_matching_md5_is_committed()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var body = "hello"u8.ToArray();

        var outcome = await TestSupport.UploadAsync(
            harness, "/vol/file.txt", body, expectedMd5: Convert.ToHexStringLower(MD5.HashData(body)));

        outcome.Node.Blob!.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(body)));
    }

    [Fact]
    public async Task PutAsync_short_body_deletes_the_temp_object_and_throws_Validation()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var shortStream = new MemoryStream("short"u8.ToArray());

        var request = new PutRequest(VirtualPath.Parse("/vol/file.txt"), shortStream, 100, null, null, null, null, false);
        var act = () => harness.Upload.PutAsync(request, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
    }

    [Fact]
    public async Task PutAsync_with_override_to_a_readonly_partition_throws_PartitionReadOnly()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("ro", state: PartitionState.ReadOnly);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray(), partitionOverride: "ro");

        await act.Should().ThrowAsync<PartitionReadOnlyException>();
    }

    [Fact]
    public async Task PutAsync_when_no_partition_fits_throws_InsufficientStorage_with_rejected_details()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("tiny", capacityBytes: 10, headroomBytes: 0);
        var content = new byte[100];

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", content);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Details.Should().ContainKey("rejected");
        var rejected = (System.Collections.IEnumerable)exception.Which.Details!["rejected"]!;
        rejected.Cast<object>().Should().ContainSingle();
    }

    [Fact]
    public async Task PutAsync_deletes_the_temp_object_when_the_adapter_put_throws()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.ThrowOn = (op, path) => op == "put" ? new IOException("disk full") : null;

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        await act.Should().ThrowAsync<IOException>();
        adapter.Calls.Should().Contain(c => c.StartsWith("stat vol/.psps-upload-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PutAsync_deletes_the_temp_object_when_the_adapter_move_throws()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        await act.Should().ThrowAsync<IOException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.Index.Blobs.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task PutAsync_stores_the_provider_hash_kind_the_adapter_reports()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.ProviderHash = "0123abcd";
        adapter.ProviderHashKindOnPut = "quickxor";

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        // Verbatim (ADR-0016): the fake also returns an MD5, which the old inference would have latched on
        // to and mislabelled the quickXor hash with.
        outcome.Node.Blob!.ProviderHash.Should().Be("0123abcd");
        outcome.Node.Blob.ProviderHashKind.Should().Be("quickxor");
    }

    /// <summary>The commit seam moves the temp object into place, and on S3 that move is a
    /// <c>CopyObject</c> that rewrites the object — so the hash the PUT reported is already stale by the
    /// time the blob row is written. The move's own report wins; the put's is only the fallback.</summary>
    [Fact]
    public async Task PutAsync_prefers_the_provider_hash_the_commit_move_reports()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.ProviderHash = "0123abcd";
        adapter.ProviderHashKindOnPut = "composite-etag";
        adapter.TransferProviderHash = "deadbeef";
        adapter.TransferProviderHashKind = "md5";

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.ProviderHash.Should().Be("deadbeef");
        outcome.Node.Blob.ProviderHashKind.Should().Be("md5");
    }

    [Fact]
    public async Task PutAsync_stores_no_provider_hash_kind_when_the_adapter_reports_none()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.ProviderHashKind.Should().BeNull();
    }

    [Fact]
    public async Task PutAsync_forwards_the_expected_sha256_to_the_adapter_as_a_put_option()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "hello"u8.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));

        await TestSupport.UploadAsync(harness, "/vol/file.txt", content, expectedSha256: sha);

        // Providers that can verify a checksum server-side need it in PutOptions; Core also verifies it
        // itself afterwards.
        adapter.PutOptionsSeen.Should().ContainSingle().Which.ExpectedSha256.Should().Be(sha);
    }
}

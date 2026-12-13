using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class NamespaceServiceTests
{
    [Fact]
    public async Task EnsureFolderAsync_creates_the_chain_and_is_idempotent()
    {
        var harness = new ServiceTestHarness();

        var leaf = await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/a/b"), TestContext.Current.CancellationToken);

        leaf.Path.Should().Be("/vol/a/b");
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == "/vol" && n.ParentId == null);
        var a = harness.Index.Nodes.Values.Single(n => n.Path == "/vol/a");
        harness.Index.Nodes.Values.Single(n => n.Path == "/vol/a/b").ParentId.Should().Be(a.Id);

        var again = await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/a/b"), TestContext.Current.CancellationToken);

        again.Id.Should().Be(leaf.Id);
        harness.Index.Nodes.Should().HaveCount(3);
    }

    [Fact]
    public async Task EnsureFolderAsync_refuses_the_root()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Root, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidPathException>()).Which.Reason.Should().Be("Root");
    }

    [Fact]
    public async Task EnsureFolderAsync_conflicts_with_a_live_file_in_the_chain()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a", "x"u8.ToArray());

        var act = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/a/b"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task ListAsync_pages_through_children_and_resolves_blob_and_partition_for_files()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b.txt", "b"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/c.txt", "c"u8.ToArray());

        var page1 = await harness.Namespace.ListAsync(VirtualPath.Parse("/vol"), new ListOptions(Limit: 2), TestContext.Current.CancellationToken);

        page1.Items.Should().HaveCount(2);
        page1.NextCursor.Should().NotBeNull();
        page1.Items.Select(i => i.Node.Name).Should().Equal("a.txt", "b.txt");
        page1.Items[0].Partition.Should().NotBeNull();
        page1.Items[0].Partition!.Id.Should().Be(partition.Id);
        page1.Items[0].Blob.Should().NotBeNull();

        var page2 = await harness.Namespace.ListAsync(VirtualPath.Parse("/vol"), new ListOptions(Limit: 2, Cursor: page1.NextCursor), TestContext.Current.CancellationToken);

        page2.Items.Should().ContainSingle();
        page2.Items[0].Node.Name.Should().Be("c.txt");
        page2.NextCursor.Should().BeNull();
    }

    [Fact]
    public async Task ListAsync_recursive_lists_the_whole_subtree()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a/x.txt", "x"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b/y.txt", "y"u8.ToArray());

        var page = await harness.Namespace.ListAsync(VirtualPath.Parse("/vol"), new ListOptions(Recursive: true), TestContext.Current.CancellationToken);

        page.Items.Select(i => i.Node.Path).Should().Contain(["/vol/a", "/vol/a/x.txt", "/vol/b", "/vol/b/y.txt"]);
    }

    [Fact]
    public async Task ListAsync_batches_blob_and_partition_lookups()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b.txt", "b"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/c.txt", "c"u8.ToArray());

        var blobCallsBefore = harness.Index.BlobGetByIdsCallCount;
        var partitionCallsBefore = harness.Index.PartitionGetAllCallCount;

        var page = await harness.Namespace.ListAsync(VirtualPath.Parse("/vol"), new ListOptions(), TestContext.Current.CancellationToken);

        page.Items.Should().HaveCount(3);
        (harness.Index.BlobGetByIdsCallCount - blobCallsBefore).Should().Be(1, "one batched GetByIdsAsync call for all 3 files' blobs, not one per file");
        (harness.Index.PartitionGetAllCallCount - partitionCallsBefore).Should().Be(1, "one GetAllAsync call for partitions, loaded once per listing");
    }

    [Fact]
    public async Task ListAsync_throws_Conflict_when_the_path_is_a_file()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        var act = () => harness.Namespace.ListAsync(VirtualPath.Parse("/vol/file.txt"), new ListOptions(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task ListAsync_throws_NotFound_when_the_path_does_not_exist()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Namespace.ListAsync(VirtualPath.Parse("/vol/missing"), new ListOptions(), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task MoveAsync_file_rewrites_the_path_and_calls_adapter_move()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a/file.txt", "x"u8.ToArray());

        var moved = await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a/file.txt"), VirtualPath.Parse("/vol/b/renamed.txt"), overwrite: false, TestContext.Current.CancellationToken);

        moved.Node.Path.Should().Be("/vol/b/renamed.txt");
        moved.Node.Name.Should().Be("renamed.txt");
        moved.Node.Id.Should().Be(uploaded.Node.Node.Id);
        adapter.Calls.Should().Contain("move vol/a/file.txt -> vol/b/renamed.txt");
        adapter.Objects.Should().ContainKey("vol/b/renamed.txt");
        harness.Index.Blobs[uploaded.Node.Blob!.Id].ProviderRef.Should().Be("vol/b/renamed.txt");

        var statAtOld = () => harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a/file.txt"), TestContext.Current.CancellationToken);
        await statAtOld.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task MoveAsync_file_compensates_the_index_when_the_adapter_throws()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());
        adapter.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/file.txt"), VirtualPath.Parse("/vol/renamed.txt"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();

        var restored = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), TestContext.Current.CancellationToken);
        restored.Node.Path.Should().Be("/vol/file.txt");
        var statAtNew = () => harness.Namespace.StatAsync(VirtualPath.Parse("/vol/renamed.txt"), TestContext.Current.CancellationToken);
        await statAtNew.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task MoveAsync_overwrite_compensates_fully_when_the_adapter_move_throws()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var source = await TestSupport.UploadAsync(harness, "/vol/a.txt", "source bytes"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", "old destination"u8.ToArray());
        var usedBytesBefore = partition.UsedBytes;
        adapter.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();

        // Source restored to its original path.
        var restoredSource = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a.txt"), TestContext.Current.CancellationToken);
        restoredSource.Node.Id.Should().Be(source.Node.Node.Id);

        // Destination fully restored: same node/blob rows, and used bytes back to what they were beforehand.
        var restoredDestination = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/b.txt"), TestContext.Current.CancellationToken);
        restoredDestination.Node.Id.Should().Be(destination.Node.Node.Id);
        restoredDestination.Blob!.Id.Should().Be(destination.Node.Blob!.Id);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob.Id);
        partition.UsedBytes.Should().Be(usedBytesBefore);

        // Both objects are still physically present on the provider — the failed move never touched either.
        adapter.Objects["vol/a.txt"].Should().Equal("source bytes"u8.ToArray());
        adapter.Objects["vol/b.txt"].Should().Equal("old destination"u8.ToArray());
    }

    [Fact]
    public async Task MoveAsync_surfaces_the_original_adapter_failure_when_the_compensation_itself_fails()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "source bytes"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b.txt", "old destination"u8.ToArray());

        // Arm the index to fail the very next transaction at the exact moment the adapter move throws — that
        // next transaction is the compensation, so both the move AND its compensation fail.
        // "move vol/a.txt -> ..." only: the overwrite trashes b.txt first, which is a move of its own.
        adapter.ThrowOn = (op, path) =>
        {
            if (op != "move" || path.Value != "vol/a.txt")
            {
                return null;
            }

            harness.Index.ThrowOnNextTransaction = new InvalidOperationException("compensation blew up");
            return new IOException("boom");
        };

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        // The caller sees why the move actually failed, not the secondary bookkeeping error that replaced it
        // before this guard existed.
        var thrown = await act.Should().ThrowAsync<IOException>();
        thrown.Which.Message.Should().Be("boom");

        // The hook fired exactly once (the compensation), so it is not still armed for a later transaction.
        harness.Index.ThrowOnNextTransaction.Should().BeNull();
    }

    [Fact]
    public async Task MoveAsync_folder_rewrites_the_subtree_and_moves_every_file()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/src/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/src/sub/b.txt", "b"u8.ToArray());

        var moved = await harness.MoveAndRunAsync("/vol/src", "/vol/dst", overwrite: false, TestContext.Current.CancellationToken);

        moved.Node.Path.Should().Be("/vol/dst");
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain(["/vol/dst", "/vol/dst/a.txt", "/vol/dst/sub", "/vol/dst/sub/b.txt"]);
        harness.Index.Nodes.Values.Select(n => n.Path).Should().NotContain(["/vol/src", "/vol/src/a.txt", "/vol/src/sub", "/vol/src/sub/b.txt"]);
        adapter.Objects.Should().ContainKey("vol/dst/a.txt");
        adapter.Objects.Should().ContainKey("vol/dst/sub/b.txt");
        adapter.Calls.Should().Contain("move vol/src/a.txt -> vol/dst/a.txt");
        adapter.Calls.Should().Contain("move vol/src/sub/b.txt -> vol/dst/sub/b.txt");
    }

    [Fact]
    public async Task MoveAsync_folder_cleans_up_every_emptied_nested_source_folder_deepest_first()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a/x/y/f1", "1"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/a/x/f2", "2"u8.ToArray());

        await harness.MoveAndRunAsync("/vol/a", "/vol/b", overwrite: false, TestContext.Current.CancellationToken);

        var deletes = adapter.Calls.Where(c => c.StartsWith("delete-folder-if-empty ", StringComparison.Ordinal)).ToList();
        deletes.Should().Equal(
            "delete-folder-if-empty vol/a/x/y",
            "delete-folder-if-empty vol/a/x",
            "delete-folder-if-empty vol/a");
    }

    [Fact]
    public async Task MoveAsync_folder_overwrite_trashes_the_destination_file()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/src/a.txt", "a"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/group/dst", "old file at dst"u8.ToArray());

        var moved = await harness.MoveAndRunAsync("/vol/src", "/vol/group/dst", overwrite: true, TestContext.Current.CancellationToken);

        moved.Node.Path.Should().Be("/vol/group/dst");
        moved.Node.Kind.Should().Be(NodeKind.Folder);
        harness.Index.Nodes[destination.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob!.Id);
        adapter.Objects.Should().ContainKey("vol/group/dst/a.txt");
        adapter.Objects[$".psps-trash/{destination.Node.Node.Id}/dst"].Should().Equal("old file at dst"u8.ToArray());
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MoveAsync_refuses_moving_a_folder_into_its_own_subtree()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/a"), TestContext.Current.CancellationToken);

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a"), VirtualPath.Parse("/vol/a/nested"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task MoveAsync_onto_itself_with_overwrite_throws_and_leaves_the_file_intact()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/file.txt", "keep me"u8.ToArray());

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/file.txt"), VirtualPath.Parse("/vol/file.txt"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Nodes.Should().ContainKey(uploaded.Node.Node.Id);
        harness.Index.Blobs.Should().ContainKey(uploaded.Node.Blob!.Id);
        adapter.Objects["vol/file.txt"].Should().Equal("keep me"u8.ToArray());
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MoveAsync_folder_onto_a_file_in_its_own_subtree_throws_without_deleting_anything()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/a"), TestContext.Current.CancellationToken);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a/sub/target.txt", "x"u8.ToArray());

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a"), VirtualPath.Parse("/vol/a/sub/target.txt"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Nodes.Should().ContainKey(uploaded.Node.Node.Id);
        harness.Index.Blobs.Should().ContainKey(uploaded.Node.Blob!.Id);
        adapter.Objects.Should().ContainKey("vol/a/sub/target.txt");
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MoveAsync_to_an_existing_file_without_overwrite_throws_AlreadyExists()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b.txt", "b"u8.ToArray());

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task MoveAsync_to_an_existing_folder_throws_Conflict()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "a"u8.ToArray());
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        var act = () => harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/dir"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task MoveAsync_with_overwrite_onto_an_existing_file_replaces_it()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var source = await TestSupport.UploadAsync(harness, "/vol/a.txt", "source bytes"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", "old destination"u8.ToArray());

        var moved = await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        moved.Node.Id.Should().Be(source.Node.Node.Id);
        moved.Node.Path.Should().Be("/vol/b.txt");
        adapter.Objects["vol/b.txt"].Should().Equal("source bytes"u8.ToArray());
        adapter.Objects.Should().NotContainKey("vol/a.txt");

        // FS §7: the destination's previous content is in the trash, not gone.
        harness.Index.Nodes[destination.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Nodes[destination.Node.Node.Id].TrashReason.Should().Be(TrashReasons.Overwrite);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob!.Id);
        adapter.Objects[$".psps-trash/{destination.Node.Node.Id}/b.txt"].Should().Equal("old destination"u8.ToArray());
        partition.UsedBytes.Should().Be("source bytes"u8.ToArray().Length + "old destination"u8.ToArray().Length);

        // Nothing is ever deleted from the provider by a move.
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));

        var statAtOld = () => harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a.txt"), TestContext.Current.CancellationToken);
        await statAtOld.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task MoveAsync_overwrite_across_partitions_trashes_the_destination_before_the_move()
    {
        var sharedLog = new List<string>();
        var adapter1 = new InMemoryAdapter { SharedCallLog = sharedLog };
        var adapter2 = new InMemoryAdapter { SharedCallLog = sharedLog };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        harness.AddPartition("p1", provider: "fake1");
        var partition2 = harness.AddPartition("p2", provider: "fake2");

        var source = await TestSupport.UploadAsync(harness, "/vol/a.txt", "source bytes"u8.ToArray(), partitionOverride: "p1");
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", "old destination"u8.ToArray(), partitionOverride: "p2");
        var destinationRef = destination.Node.Blob!.ProviderRef;

        // Isolate the move's own calls: both setup uploads above already recorded their own "move" (temp ->
        // final) into the shared log, which would otherwise make any "some move happened before some delete"
        // check trivially true regardless of whether THIS move's own move/delete are correctly ordered.
        sharedLog.Clear();

        var moved = await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        var trashSlot = $".psps-trash/{destination.Node.Node.Id}/b.txt";

        moved.Node.Id.Should().Be(source.Node.Node.Id);
        adapter1.Objects["vol/b.txt"].Should().Equal("source bytes"u8.ToArray());
        adapter2.Objects.Should().NotContainKey(destinationRef);
        adapter2.Objects[trashSlot].Should().Equal("old destination"u8.ToArray());
        harness.Index.Nodes[destination.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob.Id);
        partition2.UsedBytes.Should().Be("old destination"u8.ToArray().Length, "trashed bytes still count (FS §7)");

        // The destination's content is in the trash (on partition2) BEFORE the source moves onto its path
        // (on partition1), and nothing is deleted anywhere.
        sharedLog.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        var trashIndex = sharedLog.FindIndex(c => c == $"move {destinationRef} -> {trashSlot}");
        var moveIndex = sharedLog.FindIndex(c => c == "move vol/a.txt -> vol/b.txt");
        trashIndex.Should().BeGreaterThanOrEqualTo(0);
        moveIndex.Should().BeGreaterThan(trashIndex);
    }

    [Fact]
    public async Task DeleteAsync_permanent_removes_the_object_blob_and_node_and_adjusts_UsedBytes()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/file.txt"), recursive: false, permanent: true, TestContext.Current.CancellationToken);

        harness.Index.Nodes.Should().NotContainKey(uploaded.Node.Node.Id);
        harness.Index.Blobs.Should().NotContainKey(uploaded.Node.Blob!.Id);
        adapter.Objects.Should().NotContainKey("vol/file.txt");
        partition.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task DeleteAsync_folder_without_recursive_throws_Conflict_when_not_empty()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/dir/file.txt", "x"u8.ToArray());

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/dir"), recursive: false, permanent: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task DeleteAsync_folder_recursive_permanent_deletes_everything_underneath()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/dir/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/dir/sub/b.txt", "bb"u8.ToArray());

        await harness.DeleteAndRunAsync("/vol/dir", recursive: true, permanent: true, TestContext.Current.CancellationToken);

        harness.Index.Nodes.Values.Select(n => n.Path).Should().NotContain(["/vol/dir", "/vol/dir/a.txt", "/vol/dir/sub", "/vol/dir/sub/b.txt"]);
        adapter.Objects.Should().NotContainKey("vol/dir/a.txt");
        adapter.Objects.Should().NotContainKey("vol/dir/sub/b.txt");
        partition.UsedBytes.Should().Be(0);
    }

    /// <summary>I1: the volume delete behind S3's <c>DeleteBucket</c>. The emptiness test is inside the
    /// transaction that removes the rows, so a file that exists when it runs stops the whole delete — the
    /// folder rows stay, and no provider object is touched.</summary>
    [Fact]
    public async Task DeleteVolumeIfNoFilesAsync_removes_the_folder_rows_of_an_object_free_volume()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/dir/sub/a.txt", "a"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/dir/sub/a.txt"), recursive: false, permanent: false, TestContext.Current.CancellationToken);
        var callsBefore = adapter.Calls.Count;

        await harness.Namespace.DeleteVolumeIfNoFilesAsync(VirtualPath.Parse("/vol"), TestContext.Current.CancellationToken);

        harness.Index.Nodes.Values.Select(n => n.Path).Should().NotContain(["/vol", "/vol/dir", "/vol/dir/sub"]);
        adapter.Calls.Skip(callsBefore).Should().NotContain(c => c.StartsWith("delete", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteVolumeIfNoFilesAsync_throws_Conflict_and_deletes_nothing_when_a_file_is_under_it()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/dir/a.txt", "a"u8.ToArray());

        var act = () => harness.Namespace.DeleteVolumeIfNoFilesAsync(VirtualPath.Parse("/vol"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain(["/vol", "/vol/dir", "/vol/dir/a.txt"]);
        harness.Index.Blobs.Should().ContainKey(uploaded.Node.Blob!.Id);
        adapter.Objects.Should().ContainKey(uploaded.Node.Blob.ProviderRef);
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    /// <summary>The window I1 named: a file that appears after the caller's own emptiness check but before
    /// the delete. The re-check runs inside the transaction, so the late file is seen and nothing goes.</summary>
    [Fact]
    public async Task DeleteVolumeIfNoFilesAsync_sees_a_file_created_after_the_callers_own_check()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        // The caller looked, found no objects, and only then did an upload land.
        (await harness.Namespace.ListAsync(VirtualPath.Parse("/vol"), new ListOptions(Recursive: true), TestContext.Current.CancellationToken))
            .Items.Should().NotContain(n => n.Node.Kind == NodeKind.File);
        var late = await TestSupport.UploadAsync(harness, "/vol/dir/late.txt", "late"u8.ToArray());

        var act = () => harness.Namespace.DeleteVolumeIfNoFilesAsync(VirtualPath.Parse("/vol"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Nodes.Should().ContainKey(late.Node.Node.Id);
        adapter.Objects.Should().ContainKey(late.Node.Blob!.ProviderRef);
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeleteVolumeIfNoFilesAsync_refuses_a_path_that_is_not_a_volume()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        var act = () => harness.Namespace.DeleteVolumeIfNoFilesAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<InvalidPathException>();
    }

    [Fact]
    public async Task DeleteVolumeIfNoFilesAsync_throws_NotFound_for_a_volume_that_is_not_there()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Namespace.DeleteVolumeIfNoFilesAsync(VirtualPath.Parse("/nope"), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task DeleteAsync_refuses_the_root()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Root, recursive: true, permanent: false, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<InvalidPathException>()).Which.Reason.Should().Be("Root");
    }

    [Fact]
    public async Task CopyAsync_file_creates_a_new_blob_and_node_and_adds_to_UsedBytes()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var content = "copy me"u8.ToArray();
        var original = await TestSupport.UploadAsync(harness, "/vol/a.txt", content);

        var copy = await harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, TestContext.Current.CancellationToken);

        copy.Node.Id.Should().NotBe(original.Node.Node.Id);
        copy.Blob!.Id.Should().NotBe(original.Node.Blob!.Id);
        copy.Blob.Sha256.Should().Be(original.Node.Blob.Sha256);
        copy.Blob.Size.Should().Be(content.Length);
        partition.UsedBytes.Should().Be(content.Length * 2);

        var stillThere = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a.txt"), TestContext.Current.CancellationToken);
        stillThere.Node.Id.Should().Be(original.Node.Node.Id);
    }

    /// <summary>M6 replaces M1's "folder copy arrives in M6" refusal: a folder with nothing under it is copied
    /// on the spot (no job — there is nothing to checkpoint), and the empty subfolders come with it.</summary>
    [Fact]
    public async Task CopyAsync_an_empty_folder_is_synchronous_and_reproduces_its_subfolders()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir/empty-sub"), ct);

        var outcome = await harness.Namespace.CopyAsync(VirtualPath.Parse("/vol/dir"), VirtualPath.Parse("/vol/dir2"), overwrite: false, ct);

        outcome.Job.Should().BeNull();
        outcome.Node!.Node.Path.Should().Be("/vol/dir2");
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain(["/vol/dir2", "/vol/dir2/empty-sub"]);
    }

    [Fact]
    public async Task CopyAsync_on_a_ReadOnly_partition_throws_PartitionReadOnly()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // a reference copy writes nothing, so read-only is no obstacle to it
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "x"u8.ToArray());
        partition.State = PartitionState.ReadOnly;

        var act = () => harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionReadOnlyException>();
    }

    [Fact]
    public async Task CopyAsync_on_a_disabled_partition_throws_PartitionUnavailable()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "x"u8.ToArray());
        partition.State = PartitionState.Disabled;

        var act = () => harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
    }

    [Fact]
    public async Task CopyAsync_streamed_copy_failure_leaves_no_temp_object()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.Capabilities &= ~AdapterCapabilities.ServerSideCopy; // force the streamed OpenRead+Put+Move fallback
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "x"u8.ToArray());
        adapter.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;

        var act = () => harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();
        adapter.Objects.Should().NotContainKey("vol/b.txt");
        adapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CopyAsync_overwrite_writes_the_temp_before_touching_the_destination()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "source"u8.ToArray());
        var destinationUpload = await TestSupport.UploadAsync(harness, "/vol/b.txt", "destination"u8.ToArray());
        adapter.ThrowOn = (op, path) => op == "copy" ? new IOException("boom") : null; // fails the server-side temp copy

        var act = () => harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();
        adapter.Objects["vol/b.txt"].Should().Equal("destination"u8.ToArray());
        harness.Index.Nodes.Should().ContainKey(destinationUpload.Node.Node.Id);
        harness.Index.Blobs.Should().ContainKey(destinationUpload.Node.Blob!.Id);
    }

    [Fact]
    public async Task CopyAsync_overwrite_trashes_the_destination_and_keeps_its_bytes()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "source"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", "old destination"u8.ToArray());

        var copy = await harness.Namespace.CopyNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        copy.Node.Path.Should().Be("/vol/b.txt");
        adapter.Objects["vol/b.txt"].Should().Equal("source"u8.ToArray());
        adapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));
        adapter.Objects[$".psps-trash/{destination.Node.Node.Id}/b.txt"].Should().Equal("old destination"u8.ToArray());
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        harness.Index.Nodes[destination.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob!.Id);
        harness.Index.Nodes.Should().ContainKey(copy.Node.Id);
        partition.UsedBytes.Should().Be(("source"u8.ToArray().Length * 2) + "old destination"u8.ToArray().Length);
    }

    [Fact]
    public async Task CopyAsync_overwrite_failing_at_the_final_move_leaves_the_destination_readable()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "source"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", "destination"u8.ToArray());
        var usedBytesBefore = partition.UsedBytes;
        adapter.ThrowOn = (op, path) => op == "move" ? new IOException("boom") : null;

        var act = () => harness.Namespace.CopyNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<IOException>();

        // The destination is untouched in every sense: object, node row, blob row and used-bytes.
        adapter.Objects["vol/b.txt"].Should().Equal("destination"u8.ToArray());
        harness.Index.Nodes.Should().ContainKey(destination.Node.Node.Id);
        harness.Index.Blobs.Should().ContainKey(destination.Node.Blob!.Id);
        harness.Index.Nodes[destination.Node.Node.Id].BlobId.Should().Be(destination.Node.Blob.Id);
        partition.UsedBytes.Should().Be(usedBytesBefore);

        var stat = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/b.txt"), TestContext.Current.CancellationToken);
        stat.Blob!.Id.Should().Be(destination.Node.Blob.Id);
    }

    [Fact]
    public async Task CopyAsync_overwrite_never_deletes_the_destination_before_the_move()
    {
        var harness = new ServiceTestHarness();
        harness.DisableDedup(); // dedup.mode "reference" turns this into a reference; see the dedup tests
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "source"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/vol/b.txt", "destination"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.CopyNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, TestContext.Current.CancellationToken);

        // A same-partition overwrite needs no delete at all: the move replaces the destination atomically.
        var moveIndex = adapter.Calls.FindIndex(c => c.EndsWith("-> vol/b.txt", StringComparison.Ordinal));
        moveIndex.Should().BeGreaterThanOrEqualTo(0);
        adapter.Calls.Should().NotContain("delete vol/b.txt");
        adapter.Objects["vol/b.txt"].Should().Equal("source"u8.ToArray());
    }
}

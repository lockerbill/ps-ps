using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>FS §7 for the namespace operations that replace a file: move, copy and restore all trash what
/// they land on, before they land on it.</summary>
public sealed class NamespaceServiceTrashTests
{
    [Fact]
    public async Task MoveAsync_overwrite_trashes_the_destination_before_the_source_moves()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        await TestSupport.UploadAsync(harness, "/vol/b", "bbb"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/a", "aaaaa"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.MoveNodeAsync(VirtualPath.Parse("/vol/b"), VirtualPath.Parse("/vol/a"), overwrite: true, ct);

        var slot = $".psps-trash/{destination.Node.Node.Id}/a";
        var trashIndex = adapter.Calls.IndexOf($"move vol/a -> {slot}");
        var moveIndex = adapter.Calls.IndexOf("move vol/b -> vol/a");
        trashIndex.Should().BeGreaterThanOrEqualTo(0);
        moveIndex.Should().BeGreaterThan(trashIndex, "a's previous content is in the trash before b lands on the path");

        harness.Index.Nodes[destination.Node.Node.Id].TrashReason.Should().Be(TrashReasons.Overwrite);
        adapter.Objects[slot].Should().Equal("aaaaa"u8.ToArray());
        adapter.Objects["vol/a"].Should().Equal("bbb"u8.ToArray());
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(8);
    }

    [Fact]
    public async Task MoveAsync_onto_a_destination_that_shares_its_blob_trashes_it_without_touching_the_object()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var shared = "shared bytes"u8.ToArray();
        var canonical = await TestSupport.UploadAsync(harness, "/vol/keep", shared);
        var destination = await TestSupport.UploadAsync(harness, "/vol/zz", shared);
        await TestSupport.UploadAsync(harness, "/vol/source", "source"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.MoveNodeAsync(VirtualPath.Parse("/vol/source"), VirtualPath.Parse("/vol/zz"), overwrite: true, ct);

        // The destination was a plain reference, so trashing it is index-only: the shared object never moves.
        adapter.Calls.Should().NotContain(c => c.Contains(".psps-trash", StringComparison.Ordinal));
        adapter.Objects["vol/keep"].Should().Equal(shared);
        harness.Index.Nodes[canonical.Node.Node.Id].IsCanonical.Should().BeTrue();

        var trashed = harness.Index.Nodes[destination.Node.Node.Id];
        trashed.State.Should().Be(NodeState.Trashed);
        trashed.TrashProviderRef.Should().BeNull();
        harness.Index.Blobs[canonical.Node.Blob!.Id].RefCount.Should().Be(2);
        adapter.Objects["vol/zz"].Should().Equal("source"u8.ToArray());
    }

    [Fact]
    public async Task CopyAsync_overwrite_trashes_the_destination_first()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.DisableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        await TestSupport.UploadAsync(harness, "/vol/src", "src"u8.ToArray());
        var destination = await TestSupport.UploadAsync(harness, "/vol/dst", "dst bytes"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/src"), VirtualPath.Parse("/vol/dst"), overwrite: true, ct);

        var slot = $".psps-trash/{destination.Node.Node.Id}/dst";
        var trashIndex = adapter.Calls.IndexOf($"move vol/dst -> {slot}");
        var finalIndex = adapter.Calls.FindIndex(c => c.EndsWith("-> vol/dst", StringComparison.Ordinal));
        trashIndex.Should().BeGreaterThanOrEqualTo(0);
        finalIndex.Should().BeGreaterThan(trashIndex);

        adapter.Objects[slot].Should().Equal("dst bytes"u8.ToArray());
        adapter.Objects["vol/dst"].Should().Equal("src"u8.ToArray());
        harness.Index.Nodes[destination.Node.Node.Id].TrashReason.Should().Be(TrashReasons.Overwrite);
    }

    [Fact]
    public async Task DeleteAsync_folder_recursive_trashes_every_file_and_removes_the_folder_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var a = await TestSupport.UploadAsync(harness, "/vol/dir/a.txt", "a"u8.ToArray());
        var b = await TestSupport.UploadAsync(harness, "/vol/dir/sub/b.txt", "bb"u8.ToArray());

        await harness.DeleteAndRunAsync("/vol/dir", recursive: true, permanent: false, ct);

        // The folder rows really go; the files keep their rows in the trash, detached from the tree so the
        // parent_id foreign key stays satisfied.
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.Folder && n.Path.StartsWith("/vol/dir", StringComparison.Ordinal));
        foreach (var uploaded in new[] { a, b })
        {
            var node = harness.Index.Nodes[uploaded.Node.Node.Id];
            node.State.Should().Be(NodeState.Trashed);
            node.TrashReason.Should().Be(TrashReasons.Delete);
            node.ParentId.Should().BeNull();
        }

        adapter.Objects[$".psps-trash/{a.Node.Node.Id}/a.txt"].Should().Equal("a"u8.ToArray());
        adapter.Objects[$".psps-trash/{b.Node.Node.Id}/b.txt"].Should().Equal("bb"u8.ToArray());
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(3);

        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Should().HaveCount(2);
    }

    [Fact]
    public async Task RestoreAsync_refuses_a_live_destination_unless_overwrite_is_set()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var original = await TestSupport.UploadAsync(harness, "/vol/a.txt", "original"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);
        var squatter = await TestSupport.UploadAsync(harness, "/vol/a.txt", "squatter"u8.ToArray());

        var refused = () => harness.Trash.RestoreAsync(new RestoreRequest(original.Node.Node.Id), ct);
        await refused.Should().ThrowAsync<ConflictException>();

        var restored = await harness.Trash.RestoreAsync(
            new RestoreRequest(original.Node.Node.Id, Overwrite: true), ct);

        restored.Node.Path.Should().Be("/vol/a.txt");
        adapter.Objects["vol/a.txt"].Should().Equal("original"u8.ToArray());

        var nowTrashed = harness.Index.Nodes[squatter.Node.Node.Id];
        nowTrashed.State.Should().Be(NodeState.Trashed);
        nowTrashed.TrashReason.Should().Be(TrashReasons.Overwrite);
        adapter.Objects[$".psps-trash/{squatter.Node.Node.Id}/a.txt"].Should().Equal("squatter"u8.ToArray());
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(16);
    }

    [Fact]
    public async Task RestoreAsync_recreates_the_parent_folders_and_can_take_a_different_path()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/dir/sub/a.txt", "content"u8.ToArray());
        await harness.DeleteAndRunAsync("/vol/dir", recursive: true, permanent: false, ct);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/dir/sub" && n.State == NodeState.Live);

        var restored = await harness.Trash.RestoreAsync(
            new RestoreRequest(uploaded.Node.Node.Id, VirtualPath.Parse("/vol/other/place/b.txt")), ct);

        restored.Node.Path.Should().Be("/vol/other/place/b.txt");
        restored.Node.Name.Should().Be("b.txt");
        restored.Node.State.Should().Be(NodeState.Live);
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == "/vol/other/place" && n.Kind == NodeKind.Folder);
        adapter.Objects["vol/other/place/b.txt"].Should().Equal("content"u8.ToArray());
        adapter.Calls.Should().Contain("ensure-folder vol/other/place");

        var stat = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/other/place/b.txt"), ct);
        stat.Blob!.ProviderRef.Should().Be("vol/other/place/b.txt");
    }

    /// <summary>I-2. A restore MOVES an object that already exists and adds not one byte to the partition, so
    /// read-only is no obstacle — the same reading that lets a reference copy dedup onto an `active|readonly`
    /// partition (FS §8.1).</summary>
    [Fact]
    public async Task RestoreAsync_is_allowed_onto_a_read_only_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.txt", "content"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);
        harness.Index.Partitions[partition.Id].State = PartitionState.ReadOnly;

        var restored = await harness.Trash.RestoreAsync(new RestoreRequest(uploaded.Node.Node.Id), ct);

        restored.Node.Path.Should().Be("/vol/a.txt");
        restored.Node.State.Should().Be(NodeState.Live);
        adapter.Objects["vol/a.txt"].Should().Equal("content"u8.ToArray());
    }

    /// <summary>I-2, the other half: a disabled partition does no I/O at all (FS §4.2), so a restore onto it
    /// is refused BEFORE the destination is touched rather than attempted and half-done.</summary>
    [Theory]
    [InlineData(PartitionState.Disabled)]
    [InlineData(PartitionState.Unreachable)]
    [InlineData(PartitionState.Draining)]
    public async Task RestoreAsync_refuses_a_partition_that_is_not_active_or_read_only(PartitionState state)
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.txt", "content"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);
        harness.Index.Partitions[partition.Id].State = state;
        adapter.Calls.Clear();

        var act = () => harness.Trash.RestoreAsync(new RestoreRequest(uploaded.Node.Node.Id), ct);

        await act.Should().ThrowAsync<PartitionUnavailableException>();

        // Nothing was touched: the entry is still in the trash and its object is still in the slot.
        harness.Index.Nodes[uploaded.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        adapter.Objects.Should().ContainKey($".psps-trash/{uploaded.Node.Node.Id}/a.txt");
        adapter.Calls.Should().BeEmpty();
    }

    /// <summary>A restore onto a path an existing FOLDER occupies is a `Conflict` whether or not `overwrite`
    /// is set: overwriting a folder with a file is not an overwrite, it is a different operation.</summary>
    [Fact]
    public async Task RestoreAsync_onto_an_existing_folder_path_is_a_conflict_even_with_overwrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.txt", "content"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/folder"), ct);

        var target = VirtualPath.Parse("/vol/folder");

        var plain = () => harness.Trash.RestoreAsync(new RestoreRequest(uploaded.Node.Node.Id, target), ct);
        (await plain.Should().ThrowAsync<ConflictException>()).WithMessage("*existing folder*");

        var overwriting = () => harness.Trash.RestoreAsync(
            new RestoreRequest(uploaded.Node.Node.Id, target, Overwrite: true), ct);
        (await overwriting.Should().ThrowAsync<ConflictException>()).WithMessage("*existing folder*");

        harness.Index.Nodes[uploaded.Node.Node.Id].State.Should().Be(NodeState.Trashed);
    }

    /// <summary>A restore never re-places a file: the object comes back out of the trash slot it is already
    /// in, on the partition it is already on, whatever the placement rules would say about the destination
    /// path today. So a second partition added in the meantime gains nothing, and neither partition's
    /// `used_bytes` moves — trashed bytes already counted (FS §7).</summary>
    [Fact]
    public async Task RestoreAsync_leaves_the_object_on_its_own_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake-2"));
        var first = harness.AddPartition("p1");
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.txt", "content"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);

        var second = harness.AddPartition("p2", provider: "fake-2");
        var secondAdapter = harness.AdapterFor(second);
        var usedOnFirst = harness.Index.Partitions[first.Id].UsedBytes;

        var restored = await harness.Trash.RestoreAsync(
            new RestoreRequest(uploaded.Node.Node.Id, VirtualPath.Parse("/vol/elsewhere/b.txt")), ct);

        restored.Partition!.Id.Should().Be(first.Id);
        restored.Blob!.PartitionId.Should().Be(first.Id);
        harness.AdapterFor(first).Objects["vol/elsewhere/b.txt"].Should().Equal("content"u8.ToArray());
        secondAdapter.Objects.Should().BeEmpty();

        harness.Index.Partitions[first.Id].UsedBytes.Should().Be(usedOnFirst);
        harness.Index.Partitions[second.Id].UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task RestoreAsync_refuses_while_a_job_locks_the_destination()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/dir/a.txt", "x"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/dir/a.txt"), recursive: false, permanent: false, ct);

        await harness.Jobs.EnqueueAsync(
            new Psps.Core.Jobs.EnqueueJob(Psps.Core.Jobs.JobKinds.FolderMove, new { }, [], [VirtualPath.Parse("/vol/dir")]),
            ct);

        var act = () => harness.Trash.RestoreAsync(new RestoreRequest(uploaded.Node.Node.Id), ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }
}

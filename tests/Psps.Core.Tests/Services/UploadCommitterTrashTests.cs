using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>DS §6.1 step 8 since M6: an overwrite trashes the previous content BEFORE the new object is
/// moved into place, so the commit seam can never destroy it.</summary>
public sealed class UploadCommitterTrashTests
{
    [Fact]
    public async Task An_overwrite_trashes_the_old_object_and_writes_its_sidecar_before_the_new_object_moves()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var a = await TestSupport.UploadAsync(harness, "/vol/file.txt", "AAAAA"u8.ToArray());
        adapter.Calls.Clear();

        var b = await TestSupport.UploadAsync(harness, "/vol/file.txt", "BB"u8.ToArray());

        var slot = $".psps-trash/{a.Node.Node.Id}/file.txt";
        var moves = adapter.Calls
            .Where(c => c.StartsWith("move ", StringComparison.Ordinal) || c.StartsWith("put .psps-trash", StringComparison.Ordinal))
            .ToList();

        moves.Should().HaveCount(3);
        moves[0].Should().Be($"move vol/file.txt -> {slot}");
        moves[1].Should().Be($"put .psps-trash/{a.Node.Node.Id}/.psps-meta.json");
        moves[2].Should().EndWith("-> vol/file.txt");

        var trashed = harness.Index.Nodes[a.Node.Node.Id];
        trashed.State.Should().Be(NodeState.Trashed);
        trashed.TrashReason.Should().Be(TrashReasons.Overwrite);
        trashed.TrashOriginalPath.Should().Be("/vol/file.txt");

        b.Created.Should().BeFalse();
        adapter.Objects["vol/file.txt"].Should().Equal("BB"u8.ToArray());
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(7);
    }

    [Fact]
    public async Task An_overwrite_whose_commit_fails_keeps_the_old_content_in_the_trash_and_deletes_the_new_object()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var a = await TestSupport.UploadAsync(harness, "/vol/file.txt", "AAAAA"u8.ToArray());

        // Armed from inside the adapter so the failure lands on the COMMIT transaction, right after the new
        // object has already been moved to its final name.
        adapter.ThrowOn = (op, path) =>
        {
            if (op == "move" && path.Value.Contains(".psps-upload-", StringComparison.Ordinal))
            {
                harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");
            }

            return null;
        };

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "BB"u8.ToArray());
        await act.Should().ThrowAsync<InvalidOperationException>();

        // FS §7: the brand-new object at its final name is deleted (it has no index row at all), and A is
        // safely in the trash with a row of its own.
        adapter.Calls.Should().Contain("delete vol/file.txt");
        adapter.Objects.Should().NotContainKey("vol/file.txt");
        adapter.Objects[$".psps-trash/{a.Node.Node.Id}/file.txt"].Should().Equal("AAAAA"u8.ToArray());
        harness.Index.Nodes[a.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/file.txt" && n.State == NodeState.Live);

        // ...and it comes back.
        adapter.ThrowOn = null;
        var restored = await harness.Trash.RestoreAsync(new RestoreRequest(a.Node.Node.Id), ct);

        restored.Node.Path.Should().Be("/vol/file.txt");
        restored.Node.State.Should().Be(NodeState.Live);
        adapter.Objects["vol/file.txt"].Should().Equal("AAAAA"u8.ToArray());
    }

    [Fact]
    public async Task A_cross_partition_overwrite_trashes_the_old_object_on_its_own_partition_and_deletes_nothing()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var partition1 = harness.AddPartition("p1", provider: "fake1");
        var partition2 = harness.AddPartition("p2", provider: "fake2");
        var adapter1 = (InMemoryAdapter)harness.Factories[0].Adapter;
        var adapter2 = (InMemoryAdapter)harness.Factories[1].Adapter;

        var a = await TestSupport.UploadAsync(harness, "/vol/file.txt", "AAAAA"u8.ToArray(), partitionOverride: "p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "BB"u8.ToArray(), partitionOverride: "p2");

        adapter1.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        adapter1.Objects.Should().NotContainKey("vol/file.txt");
        adapter1.Objects[$".psps-trash/{a.Node.Node.Id}/file.txt"].Should().Equal("AAAAA"u8.ToArray());
        adapter2.Objects["vol/file.txt"].Should().Equal("BB"u8.ToArray());
        harness.Index.Partitions[partition1.Id].UsedBytes.Should().Be(5);
        harness.Index.Partitions[partition2.Id].UsedBytes.Should().Be(2);
    }

    [Fact]
    public async Task Re_uploading_the_same_content_trashes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "AAAAA"u8.ToArray());
        adapter.Calls.Clear();

        var again = await TestSupport.UploadAsync(harness, "/vol/file.txt", "AAAAA"u8.ToArray());

        again.Created.Should().BeFalse();
        again.Node.Node.Id.Should().Be(first.Node.Node.Id, "step 7 is a metadata-only update");
        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Should().BeEmpty();
        adapter.Calls.Should().NotContain(c => c.Contains(".psps-trash", StringComparison.Ordinal));
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(5);
    }

    [Fact]
    public async Task A_dedup_hit_over_a_different_live_node_trashes_that_node_and_creates_a_reference()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var shared = "shared content"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        var doomed = await TestSupport.UploadAsync(harness, "/vol/b.bin", "only b has this"u8.ToArray());

        var outcome = await TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        outcome.Created.Should().BeFalse();
        outcome.Node.Node.IsCanonical.Should().BeFalse("the new node is a reference to a.bin's blob");
        outcome.Node.Node.Path.Should().Be("/vol/b.bin");

        var trashed = harness.Index.Nodes[doomed.Node.Node.Id];
        trashed.State.Should().Be(NodeState.Trashed);
        trashed.TrashReason.Should().Be(TrashReasons.Overwrite);
        trashed.TrashProviderRef.Should().Be($".psps-trash/{doomed.Node.Node.Id}/b.bin");
        adapter.Objects[$".psps-trash/{doomed.Node.Node.Id}/b.bin"].Should().Equal("only b has this"u8.ToArray());

        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items
            .Should().ContainSingle().Which.Node.Id.Should().Be(doomed.Node.Node.Id);
    }
}

using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>FS §7 / DS §8.4: a delete moves the previous content into the trash instead of deleting it, and
/// only <c>permanent: true</c> still reaches <c>IStorageAdapter.DeleteAsync</c>.</summary>
public sealed class TrashServiceTests
{
    [Fact]
    public async Task DeleteAsync_moves_the_object_into_the_trash_slot_and_writes_the_sidecar()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        var nodeId = put.Node.Node.Id;
        var usedBefore = harness.Index.Partitions[partition.Id].UsedBytes;
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);

        var trashed = harness.Index.Nodes[nodeId];
        trashed.State.Should().Be(NodeState.Trashed);
        trashed.TrashedAt.Should().Be(harness.Clock.UtcNow);
        trashed.TrashOriginalPath.Should().Be("/vol/a.txt");
        trashed.TrashReason.Should().Be(TrashReasons.Delete);
        trashed.TrashProviderRef.Should().Be($".psps-trash/{nodeId}/a.txt");

        adapter.Calls.Should().Contain($"move vol/a.txt -> .psps-trash/{nodeId}/a.txt");
        adapter.Calls.Should().Contain($"put .psps-trash/{nodeId}/.psps-meta.json");
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));

        var sidecarJson = System.Text.Encoding.UTF8.GetString(adapter.Objects[$".psps-trash/{nodeId}/.psps-meta.json"]);
        using var sidecar = JsonDocument.Parse(sidecarJson);
        sidecar.RootElement.GetProperty("originalPath").GetString().Should().Be("/vol/a.txt");
        sidecar.RootElement.GetProperty("reason").GetString().Should().Be(TrashReasons.Delete);
        sidecar.RootElement.GetProperty("trashedAt").GetDateTimeOffset().Should().Be(harness.Clock.UtcNow);
        sidecar.RootElement.GetProperty("sha256").GetString().Should().Be(put.Node.Blob!.Sha256);
        sidecar.RootElement.GetProperty("size").GetInt64().Should().Be(5);

        // Trashed bytes still count against the partition (FS §7) and the blob row survives.
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(usedBefore);
        harness.Index.Blobs.Should().ContainKey(put.Node.Blob!.Id);

        (await ((Psps.Core.Abstractions.Index.INodeRepository)harness.Index)
            .GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), ct)).Should().BeNull();

        var page = await harness.Trash.ListAsync(new TrashListOptions(), ct);
        page.Items.Should().ContainSingle().Which.Node.Id.Should().Be(nodeId);
        (await harness.Trash.GetAsync(nodeId, ct)).Node.Id.Should().Be(nodeId);
    }

    [Fact]
    public async Task DeleteAsync_permanent_deletes_the_object_the_blob_row_and_the_used_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: true, ct);

        adapter.Calls.Should().Contain("delete vol/a.txt");
        harness.Index.Nodes.Should().NotContainKey(put.Node.Node.Id);
        harness.Index.Blobs.Should().NotContainKey(put.Node.Blob!.Id);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(0);
        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task TrashFileAsync_leaves_the_node_live_when_the_move_fails()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        adapter.ThrowOn = (op, path) => op == "move" ? new StorageException("fake", "nope") : null;

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);

        await act.Should().ThrowAsync<StorageException>();

        var node = harness.Index.Nodes[put.Node.Node.Id];
        node.State.Should().Be(NodeState.Live);
        node.TrashedAt.Should().BeNull();
        node.TrashProviderRef.Should().BeNull();
        adapter.Objects.Should().ContainKey("vol/a.txt");
    }

    [Fact]
    public async Task TrashFileAsync_moves_the_object_back_when_the_sidecar_cannot_be_written()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        adapter.ThrowOn = (op, path) => op == "put" ? new StorageException("fake", "nope") : null;

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, ct);

        await act.Should().ThrowAsync<StorageException>();

        harness.Index.Nodes[put.Node.Node.Id].State.Should().Be(NodeState.Live);
        adapter.Objects.Should().ContainKey("vol/a.txt");
    }

    [Fact]
    public async Task GetAsync_refuses_a_live_node()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());

        var act = () => harness.Trash.GetAsync(put.Node.Node.Id, ct);

        await act.Should().ThrowAsync<Psps.Core.Errors.NotFoundException>();
    }

    [Fact]
    public async Task ListAsync_orders_newest_first_filters_on_the_original_path_and_pages_stably()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var ids = new List<string>();
        foreach (var name in new[] { "a", "b", "c" })
        {
            var put = await TestSupport.UploadAsync(harness, $"/vol/{name}.txt", "x"u8.ToArray());
            ids.Add(put.Node.Node.Id);
            harness.Clock.Advance(TimeSpan.FromMinutes(1));
            await harness.Namespace.DeleteAsync(VirtualPath.Parse($"/vol/{name}.txt"), recursive: false, permanent: false, ct);
        }

        var other = await TestSupport.UploadAsync(harness, "/wol/d.txt", "x"u8.ToArray());
        harness.Clock.Advance(TimeSpan.FromMinutes(1));
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/wol/d.txt"), recursive: false, permanent: false, ct);

        var all = await harness.Trash.ListAsync(new TrashListOptions(), ct);
        all.Items.Select(e => e.Node.Id).Should().Equal(other.Node.Node.Id, ids[2], ids[1], ids[0]);

        var filtered = await harness.Trash.ListAsync(new TrashListOptions(PathPrefix: "/vol/"), ct);
        filtered.Items.Select(e => e.Node.Id).Should().Equal(ids[2], ids[1], ids[0]);

        var first = await harness.Trash.ListAsync(new TrashListOptions(Limit: 2), ct);
        first.Items.Should().HaveCount(2);
        first.NextCursor.Should().NotBeNull();
        var second = await harness.Trash.ListAsync(new TrashListOptions(Cursor: first.NextCursor, Limit: 2), ct);
        second.Items.Select(e => e.Node.Id).Should().Equal(ids[1], ids[0]);
        second.NextCursor.Should().BeNull();
    }
}

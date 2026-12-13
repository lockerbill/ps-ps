using System.Text.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>DS §8.3 cases (a)–(e), the five ways a shared blob and the trash interact. Every test starts
/// from the same shape: <c>/vol/x</c> holds the object, <c>/vol/y</c> is a reference to the same blob, and
/// the blob's <c>ref_count</c> is 2.</summary>
public sealed class TrashDedupCasesTests
{
    private static ServiceTestHarness NewHarness(out Partition partition, out InMemoryAdapter adapter)
    {
        var harness = new ServiceTestHarness();
        harness.EnableDedup();
        partition = harness.AddPartition("p1");
        adapter = harness.AdapterFor(partition);
        return harness;
    }

    private static async Task<(string XId, string YId, string BlobId)> SeedAsync(ServiceTestHarness harness)
    {
        var content = "shared bytes"u8.ToArray();
        var x = await TestSupport.UploadAsync(harness, "/vol/x", content);
        var y = await TestSupport.UploadAsync(harness, "/vol/y", content);

        x.Node.Node.IsCanonical.Should().BeTrue();
        y.Node.Node.IsCanonical.Should().BeFalse();
        y.Node.Blob!.Id.Should().Be(x.Node.Blob!.Id);

        return (x.Node.Node.Id, y.Node.Node.Id, x.Node.Blob.Id);
    }

    [Fact]
    public async Task Case_a_trashing_the_canonical_node_promotes_the_object_and_leaves_no_trash_ref()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);

        adapter.Calls.Should().Contain("move vol/x -> vol/y");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/y");

        var x = harness.Index.Nodes[xId];
        x.State.Should().Be(NodeState.Trashed);
        x.TrashProviderRef.Should().BeNull("the object went to the surviving live reference, not to a trash slot");
        x.IsCanonical.Should().BeFalse();

        harness.Index.Nodes[yId].IsCanonical.Should().BeTrue();
        var blob = harness.Index.Blobs[blobId];
        blob.HolderNodeId.Should().Be(yId);
        blob.ProviderRef.Should().Be("vol/y");
        blob.RefCount.Should().Be(2, "a trashed node is still a reference");
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be("shared bytes"u8.ToArray().Length);
    }

    /// <summary>DS §8.3 (a) is a WRITE to the surviving reference's path, so it is refused while a job holds
    /// a lock over that path — the same guard the promote-on-purge path takes, and for the same reason: a
    /// <c>folder-move</c> rewriting <c>/vol/b</c> is about to move this very object to this very place, and
    /// one of the two moves would then find no source. Refused before the provider is touched at all.</summary>
    [Fact]
    public async Task Case_a_is_refused_while_a_job_locks_the_promote_target()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);

        var content = "shared bytes"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/a/x", content);
        await TestSupport.UploadAsync(harness, "/vol/b/x", content);

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [], [VirtualPath.Parse("/vol/b")]),
            ct);

        adapter.Calls.Clear();
        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a/x"), recursive: false, permanent: false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
        adapter.Calls.Should().BeEmpty("nothing may reach the provider before the lock is checked");
        harness.Index.Nodes.Values.Should().OnlyContain(n => n.State != NodeState.Trashed);
    }

    [Fact]
    public async Task Case_b_trashing_the_last_live_reference_moves_the_object_into_its_trash_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/y"), recursive: false, permanent: false, ct);

        var slot = $".psps-trash/{yId}/y";
        adapter.Calls.Should().Contain($"move vol/y -> {slot}");
        adapter.Calls.Should().Contain($"put .psps-trash/{yId}/.psps-meta.json");
        adapter.Objects[slot].Should().Equal("shared bytes"u8.ToArray());

        var y = harness.Index.Nodes[yId];
        y.State.Should().Be(NodeState.Trashed);
        y.TrashProviderRef.Should().Be(slot);

        var blob = harness.Index.Blobs[blobId];
        blob.HolderNodeId.Should().Be(yId);
        blob.RefCount.Should().Be(2);
        harness.Index.Nodes[xId].TrashProviderRef.Should().BeNull();

        var sidecar = JsonDocument.Parse(adapter.Objects[$".psps-trash/{yId}/.psps-meta.json"]);
        sidecar.RootElement.GetProperty("originalPath").GetString().Should().Be("/vol/y");
        sidecar.Dispose();
    }

    [Fact]
    public async Task Case_c_restoring_while_a_live_canonical_exists_makes_the_node_a_reference()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);
        adapter.Calls.Clear();

        var restored = await harness.Trash.RestoreAsync(new RestoreRequest(xId), ct);

        adapter.Calls.Should().BeEmpty("a live canonical already holds the object, so nothing moves");
        restored.Node.Path.Should().Be("/vol/x");
        restored.Node.State.Should().Be(NodeState.Live);
        restored.Node.IsCanonical.Should().BeFalse();
        restored.Node.TrashedAt.Should().BeNull();
        restored.Node.TrashReason.Should().BeNull();

        var blob = harness.Index.Blobs[blobId];
        blob.HolderNodeId.Should().Be(yId);
        blob.ProviderRef.Should().Be("vol/y");
        blob.RefCount.Should().Be(2);
    }

    [Fact]
    public async Task Case_d_restoring_the_holder_when_nothing_is_live_brings_the_object_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/y"), recursive: false, permanent: false, ct);
        adapter.Calls.Clear();

        var y = await harness.Trash.RestoreAsync(new RestoreRequest(yId), ct);

        adapter.Calls.Should().Contain($"move .psps-trash/{yId}/y -> vol/y");
        adapter.Calls.Should().Contain($"delete .psps-trash/{yId}/.psps-meta.json");
        adapter.Objects["vol/y"].Should().Equal("shared bytes"u8.ToArray());
        y.Node.IsCanonical.Should().BeTrue();
        harness.Index.Blobs[blobId].ProviderRef.Should().Be("vol/y");

        // ...and the other trashed node comes back as a plain reference.
        var x = await harness.Trash.RestoreAsync(new RestoreRequest(xId), ct);
        x.Node.IsCanonical.Should().BeFalse();
        x.Node.Path.Should().Be("/vol/x");
        harness.Index.Blobs[blobId].RefCount.Should().Be(2);
    }

    [Fact]
    public async Task Case_d_restoring_a_non_holder_moves_the_object_out_of_the_holders_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/y"), recursive: false, permanent: false, ct);
        adapter.Calls.Clear();

        var x = await harness.Trash.RestoreAsync(new RestoreRequest(xId), ct);

        adapter.Calls.Should().Contain($"move .psps-trash/{yId}/y -> vol/x");
        adapter.Objects["vol/x"].Should().Equal("shared bytes"u8.ToArray());
        x.Node.IsCanonical.Should().BeTrue();

        var yNode = harness.Index.Nodes[yId];
        yNode.State.Should().Be(NodeState.Trashed, "the old holder stays trashed, now without an object");
        yNode.TrashProviderRef.Should().BeNull();
        yNode.IsCanonical.Should().BeFalse();

        var blob = harness.Index.Blobs[blobId];
        blob.HolderNodeId.Should().Be(xId);
        blob.ProviderRef.Should().Be("vol/x");
        blob.RefCount.Should().Be(2);
    }

    [Fact]
    public async Task Case_e_purging_the_holder_rehomes_the_object_to_the_next_holders_slot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out var adapter);
        var (xId, yId, blobId) = await SeedAsync(harness);
        var size = "shared bytes"u8.ToArray().Length;

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: false, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/y"), recursive: false, permanent: false, ct);
        adapter.Calls.Clear();

        await harness.Trash.PurgeAsync(yId, ct);

        adapter.Calls.Should().Contain($"move .psps-trash/{yId}/y -> .psps-trash/{xId}/x");
        adapter.Calls.Should().Contain($"put .psps-trash/{xId}/.psps-meta.json");
        adapter.Calls.Should().Contain($"delete .psps-trash/{yId}/.psps-meta.json");
        adapter.Objects[$".psps-trash/{xId}/x"].Should().Equal("shared bytes"u8.ToArray());

        harness.Index.Nodes.Should().NotContainKey(yId);
        var x = harness.Index.Nodes[xId];
        x.TrashProviderRef.Should().Be($".psps-trash/{xId}/x");
        var blob = harness.Index.Blobs[blobId];
        blob.HolderNodeId.Should().Be(xId);
        blob.RefCount.Should().Be(1);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(size);

        var sidecar = JsonDocument.Parse(adapter.Objects[$".psps-trash/{xId}/.psps-meta.json"]);
        sidecar.RootElement.GetProperty("originalPath").GetString().Should().Be("/vol/x");
        sidecar.Dispose();

        // Purging the LAST reference is the one path that really deletes the object (FS §7).
        adapter.Calls.Clear();
        await harness.Trash.PurgeAsync(xId, ct);

        adapter.Calls.Should().Contain($"delete .psps-trash/{xId}/x");
        adapter.Calls.Should().Contain($"delete .psps-trash/{xId}/.psps-meta.json");
        adapter.Objects.Should().BeEmpty();
        harness.Index.Blobs.Should().NotContainKey(blobId);
        harness.Index.Nodes.Should().NotContainKey(xId);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task PurgeOlderThanAsync_only_purges_entries_past_the_cutoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out _);

        var old = await TestSupport.UploadAsync(harness, "/vol/old.bin", "old"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/old.bin"), recursive: false, permanent: false, ct);

        harness.Clock.Advance(TimeSpan.FromHours(2));
        var recent = await TestSupport.UploadAsync(harness, "/vol/recent.bin", "recent"u8.ToArray());
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/recent.bin"), recursive: false, permanent: false, ct);

        var purged = await harness.Trash.PurgeOlderThanAsync(TimeSpan.FromHours(1), ct);

        purged.Purged.Should().Be(1);
        purged.Skipped.Should().Be(0);
        harness.Index.Nodes.Should().NotContainKey(old.Node.Node.Id);
        harness.Index.Nodes[recent.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be("recent"u8.ToArray().Length);
    }

    /// <summary>I-8. Purging a trashed HOLDER whose blob still has a live reference promotes the object onto
    /// that live node's PATH — a write, to a path a <c>folder-move</c> may be rewriting and whose object the
    /// job is about to move to the same place. So the sweep leaves that entry alone (the next sweep purges it,
    /// once the job has finished) and gets on with the rest, while a single purge — which a client asked for
    /// by name — surfaces the 409.
    ///
    /// <para>The shape is built directly on the index. Every route Core has today leaves the blob's holder
    /// LIVE: trashing a holder with live references moves the object to one of them (case (a)), so a trashed
    /// holder beside a live reference is what a crash, a rescan or (in M7) a migration leaves behind rather
    /// than something a client can ask for. The branch it lands in is real code, and this is what pins
    /// it.</para></summary>
    [Fact]
    public async Task PurgeOlderThanAsync_skips_an_entry_whose_promote_target_is_locked()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);

        var content = "shared bytes"u8.ToArray();
        var live = await TestSupport.UploadAsync(harness, "/vol/live/ref.bin", content);
        var doomed = await TestSupport.UploadAsync(harness, "/vol/doomed.bin", content);
        var other = await TestSupport.UploadAsync(harness, "/vol/other.bin", "other bytes"u8.ToArray());

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/doomed.bin"), recursive: false, permanent: false, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/other.bin"), recursive: false, permanent: false, ct);

        var doomedId = doomed.Node.Node.Id;
        harness.Index.Nodes[doomedId].IsCanonical = true;
        harness.Index.Nodes[live.Node.Node.Id].IsCanonical = false;
        harness.Index.Blobs[live.Node.Blob!.Id].HolderNodeId = doomedId;

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [], [VirtualPath.Parse("/vol/live")]),
            ct);

        harness.Clock.Advance(TimeSpan.FromHours(2));
        var summary = await harness.Trash.PurgeOlderThanAsync(TimeSpan.FromHours(1), ct);

        summary.Purged.Should().Be(1);
        summary.Skipped.Should().Be(1);
        harness.Index.Nodes.Should().NotContainKey(other.Node.Node.Id);
        harness.Index.Nodes[doomedId].State.Should().Be(NodeState.Trashed);

        var single = () => harness.Trash.PurgeAsync(doomedId, ct);
        await single.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task PurgeAsync_refuses_a_node_that_is_not_trashed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        var (xId, _, _) = await SeedAsync(harness);

        var act = () => harness.Trash.PurgeAsync(xId, ct);

        await act.Should().ThrowAsync<Psps.Core.Errors.NotFoundException>();
    }
}

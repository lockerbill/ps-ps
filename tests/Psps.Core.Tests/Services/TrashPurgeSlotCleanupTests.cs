using FluentAssertions;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>What is left on the provider once a trash slot is empty (FS §7, carried from the M7 close-out).
/// A purge deletes the object and its sidecar, which used to leave <c>.psps-trash/&lt;nodeId&gt;/</c> behind
/// as an empty directory — visible in the provider's own UI, and one per file ever deleted. Offering the slot
/// to <c>DeleteFolderIfEmptyAsync</c> is not an object delete (FS §7's list is unchanged): the adapter
/// removes the folder only when nothing is under it, and never fails a caller's operation.</summary>
public sealed class TrashPurgeSlotCleanupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Purging_the_last_reference_offers_the_emptied_slot_for_removal()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        var nodeId = put.Node.Node.Id;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, Ct);
        adapter.Calls.Clear();

        await harness.Trash.PurgeAsync(nodeId, Ct);

        adapter.Calls.Should().Contain($"delete .psps-trash/{nodeId}/a.txt");
        adapter.Calls.Should().Contain($"delete .psps-trash/{nodeId}/.psps-meta.json");
        adapter.Calls.Should().Contain($"delete-folder-if-empty .psps-trash/{nodeId}");
        adapter.Calls.Should().NotContain("delete-folder-if-empty .psps-trash");
    }

    /// <summary>Order matters: the slot is offered AFTER the object and the sidecar have gone, or the adapter
    /// would find it non-empty and leave it.</summary>
    [Fact]
    public async Task The_slot_is_offered_after_its_contents_are_gone()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var put = await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        var nodeId = put.Node.Node.Id;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: false, Ct);
        adapter.Calls.Clear();

        await harness.Trash.PurgeAsync(nodeId, Ct);

        adapter.Calls.IndexOf($"delete-folder-if-empty .psps-trash/{nodeId}")
            .Should().BeGreaterThan(adapter.Calls.IndexOf($"delete .psps-trash/{nodeId}/.psps-meta.json"));
    }

    /// <summary>A permanent delete of a live file never had a slot: the object sits at its mirrored path, so
    /// there is nothing to tidy and nothing under <c>.psps-trash</c> to offer.</summary>
    [Fact]
    public async Task A_permanent_delete_of_a_live_file_offers_no_slot()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        await TestSupport.UploadAsync(harness, "/vol/a.txt", "hello"u8.ToArray());
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.txt"), recursive: false, permanent: true, Ct);

        adapter.Calls.Should().NotContain(c => c.StartsWith("delete-folder-if-empty .psps-trash", StringComparison.Ordinal));
    }

    /// <summary>The other branch of a purge (DS §8.3 (e)): the blob still has a trashed reference, so the
    /// object is re-homed into the NEXT holder's slot rather than deleted. The purged node's slot is emptied
    /// by the move and is offered; the receiving slot now holds the object and must not be.</summary>
    [Fact]
    public async Task A_purge_that_re_homes_the_object_offers_only_the_slot_it_emptied()
    {
        var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var payload = "shared"u8.ToArray();
        var first = await TestSupport.UploadAsync(harness, "/vol/one.txt", payload);
        var second = await TestSupport.UploadAsync(harness, "/vol/two.txt", payload);
        var blobId = first.Node.Blob!.Id;
        second.Node.Blob!.Id.Should().Be(blobId, "the second upload is a dedup reference");

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/one.txt"), recursive: false, permanent: false, Ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/two.txt"), recursive: false, permanent: false, Ct);

        // Trashing the first one promoted the object onto the still-live second path (DS §8.3 (a)), so the
        // holder after both deletes is whichever node the index says — purging THAT is the re-home case.
        var holderId = harness.Index.Blobs[blobId].HolderNodeId;
        var otherId = new[] { first.Node.Node.Id, second.Node.Node.Id }
            .Single(id => !string.Equals(id, holderId, StringComparison.Ordinal));
        adapter.Calls.Clear();

        await harness.Trash.PurgeAsync(holderId, Ct);

        adapter.Calls.Should().Contain(c => c.StartsWith($"move .psps-trash/{holderId}/", StringComparison.Ordinal));
        adapter.Calls.Should().Contain($"delete-folder-if-empty .psps-trash/{holderId}");
        adapter.Calls.Should().NotContain($"delete-folder-if-empty .psps-trash/{otherId}");
    }
}

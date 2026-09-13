using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Reference-mode dedup (DS §8.3, FS §8.1): reference counting, the holder rule and canonical
/// promotion, plus what delete/copy/move do once several nodes share one object.</summary>
public sealed class BlobServiceTests
{
    private static ServiceTestHarness NewDedupHarness(out Partition partition, out InMemoryAdapter adapter)
    {
        var harness = new ServiceTestHarness();
        harness.EnableDedup();
        partition = harness.AddPartition("p1");
        adapter = harness.AdapterFor(partition);
        return harness;
    }

    [Fact]
    public async Task A_second_upload_of_the_same_content_becomes_a_reference_to_the_first()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();

        var first = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var second = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        second.Node.Blob!.Id.Should().Be(first.Node.Blob!.Id, "the content is already stored");
        second.Node.Node.IsCanonical.Should().BeFalse();
        first.Node.Node.IsCanonical.Should().BeTrue();
        second.Node.Blob.RefCount.Should().Be(2);

        partition.UsedBytes.Should().Be(content.Length, "a reference stores no new bytes");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
    }

    [Fact]
    public async Task Deleting_the_canonical_node_moves_the_object_to_the_smallest_path_reference()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        // Two references, so the promotion has a genuine choice: "/vol/b.bin" sorts before "/vol/c.bin".
        await TestSupport.UploadAsync(harness, "/vol/c.bin", content);
        var promoted = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: true, ct);

        var blob = harness.Index.Blobs[canonical.Node.Blob!.Id];
        blob.RefCount.Should().Be(2);
        blob.ProviderRef.Should().Be("vol/b.bin");
        blob.HolderNodeId.Should().Be(promoted.Node.Node.Id);
        harness.Index.Nodes[promoted.Node.Node.Id].IsCanonical.Should().BeTrue();
        harness.Index.Nodes.Values.Single(n => n.Path == "/vol/c.bin").IsCanonical.Should().BeFalse();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/a.bin");

        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/b.bin");
        adapter.Objects["vol/b.bin"].Should().Equal(content);
        partition.UsedBytes.Should().Be(content.Length, "the same bytes are still stored exactly once");

        // The object moves BEFORE any index change: the index must never point at a location the provider
        // has not confirmed (FS §8.1).
        adapter.Calls.Should().StartWith(["move vol/a.bin -> vol/b.bin"]);
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_failed_promotion_move_leaves_the_index_untouched_and_rethrows()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        adapter.ThrowOn = (op, _) => op == "move" ? new IOException("boom") : null;

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: true, ct);

        await act.Should().ThrowAsync<IOException>();

        // "Better a failed delete than a dangling reference" (FS §8.1).
        var blob = harness.Index.Blobs[canonical.Node.Blob!.Id];
        blob.RefCount.Should().Be(2);
        blob.ProviderRef.Should().Be("vol/a.bin");
        blob.HolderNodeId.Should().Be(canonical.Node.Node.Id);
        harness.Index.Nodes.Should().ContainKey(canonical.Node.Node.Id);
        harness.Index.Nodes[reference.Node.Node.Id].IsCanonical.Should().BeFalse();
        adapter.Objects.Should().ContainKey("vol/a.bin");
        partition.UsedBytes.Should().Be(content.Length);
    }

    [Fact]
    public async Task Deleting_a_reference_drops_the_count_and_never_touches_the_object()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        adapter.Calls.Clear();

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/b.bin"), recursive: false, permanent: true, ct);

        harness.Index.Blobs[canonical.Node.Blob!.Id].RefCount.Should().Be(1);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/b.bin");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
        adapter.Calls.Should().NotContain(c => c.StartsWith("move ", StringComparison.Ordinal) || c == "delete vol/a.bin");
        partition.UsedBytes.Should().Be(content.Length);
    }

    [Fact]
    public async Task Deleting_the_last_reference_deletes_the_object_the_blob_row_and_the_used_bytes()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/b.bin"), recursive: false, permanent: true, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: true, ct);

        harness.Index.Blobs.Should().NotContainKey(canonical.Node.Blob!.Id);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        adapter.Objects.Should().NotContainKey("vol/a.bin");
        partition.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task Copy_with_dedup_on_creates_a_reference_and_never_touches_the_provider()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "copy me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.txt", content, contentType: "text/plain");
        adapter.Calls.Clear();

        var copy = await harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, ct);

        copy.Blob!.Id.Should().Be(original.Node.Blob!.Id, "FS §3.3: with dedup on, a copy references the existing blob");
        copy.Node.IsCanonical.Should().BeFalse();
        copy.Node.ContentType.Should().Be("text/plain");
        copy.Blob.RefCount.Should().Be(2);
        partition.UsedBytes.Should().Be(content.Length);
        adapter.Calls.Should().BeEmpty("no bytes are read, written or copied");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.txt");
    }

    [Fact]
    public async Task Copy_with_dedup_off_still_creates_a_second_object()
    {
        using var harness = new ServiceTestHarness();
        harness.DisableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "copy me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.txt", content);

        var copy = await harness.Namespace.CopyNodeAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, ct);

        copy.Blob!.Id.Should().NotBe(original.Node.Blob!.Id);
        copy.Node.IsCanonical.Should().BeTrue();
        partition.UsedBytes.Should().Be(content.Length * 2);
        adapter.Objects.Keys.Should().BeEquivalentTo(["vol/a.txt", "vol/b.txt"]);
    }

    [Fact]
    public async Task Moving_a_reference_rewrites_the_path_only()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        adapter.Calls.Clear();

        var moved = await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/b.bin"), VirtualPath.Parse("/vol/sub/moved.bin"), overwrite: false, ct);

        moved.Node.Id.Should().Be(reference.Node.Node.Id);
        moved.Node.Path.Should().Be("/vol/sub/moved.bin");
        moved.Node.IsCanonical.Should().BeFalse();

        adapter.Calls.Should().NotContain(c => c.StartsWith("move ", StringComparison.Ordinal));
        harness.Index.Blobs[canonical.Node.Blob!.Id].ProviderRef.Should().Be("vol/a.bin");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
        partition.UsedBytes.Should().Be(content.Length);
    }

    [Fact]
    public async Task Moving_the_canonical_node_still_moves_the_object_while_a_reference_exists()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        adapter.Calls.Clear();

        await harness.Namespace.MoveNodeAsync(VirtualPath.Parse("/vol/a.bin"), VirtualPath.Parse("/vol/z.bin"), overwrite: false, ct);

        // FS §8.1: moving the canonical node moves the object with it and needs no promotion.
        adapter.Calls.Should().Contain("move vol/a.bin -> vol/z.bin");
        harness.Index.Blobs[canonical.Node.Blob!.Id].ProviderRef.Should().Be("vol/z.bin");
        harness.Index.Nodes[reference.Node.Node.Id].IsCanonical.Should().BeFalse();
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/z.bin");
    }

    [Fact]
    public async Task Overwriting_a_shared_reference_keeps_the_other_references_content()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var shared = "shared bytes"u8.ToArray();
        var replacement = "brand new bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        var overwritten = await TestSupport.UploadAsync(harness, "/vol/b.bin", replacement);

        overwritten.Created.Should().BeFalse("the path already had a live node");
        overwritten.Node.Blob!.Id.Should().NotBe(canonical.Node.Blob!.Id);
        harness.Index.Blobs[canonical.Node.Blob.Id].RefCount.Should().Be(
            2, "b.bin was trashed, not purged, and a trashed node is still a reference (DS §8.4)");
        adapter.Objects["vol/a.bin"].Should().Equal(shared, "the other reference's content is untouched");
        adapter.Objects["vol/b.bin"].Should().Equal(replacement);
        partition.UsedBytes.Should().Be(shared.Length + replacement.Length);

        var statA = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a.bin"), ct);
        statA.Node.IsCanonical.Should().BeTrue();
    }

    [Fact]
    public async Task Overwriting_the_canonical_node_of_a_shared_blob_promotes_before_storing_the_new_content()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var shared = "shared bytes"u8.ToArray();
        var replacement = "brand new bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        var overwritten = await TestSupport.UploadAsync(harness, "/vol/a.bin", replacement);

        overwritten.Created.Should().BeFalse();
        adapter.Objects["vol/a.bin"].Should().Equal(replacement);
        adapter.Objects["vol/b.bin"].Should().Equal(shared, "the surviving reference took the old object over");

        var oldBlob = harness.Index.Blobs[canonical.Node.Blob!.Id];
        oldBlob.RefCount.Should().Be(2, "the trashed node is still a reference");
        oldBlob.ProviderRef.Should().Be("vol/b.bin");
        harness.Index.Nodes[reference.Node.Node.Id].IsCanonical.Should().BeTrue();
        partition.UsedBytes.Should().Be(shared.Length + replacement.Length);

        var statB = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/b.bin"), ct);
        statB.Blob!.Sha256.Should().Be(canonical.Node.Blob.Sha256);
    }

    [Fact]
    public async Task LinkAsync_creates_a_reference_and_reports_BlobNotFound_for_unknown_content()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "link me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var sha = original.Node.Blob!.Sha256;

        var (linked, created) = await harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/sub/c.bin"), sha, content.Length, overwrite: false, mtime: null, contentType: null, ct);

        created.Should().BeTrue();
        linked.Blob!.Id.Should().Be(original.Node.Blob.Id);
        linked.Node.IsCanonical.Should().BeFalse();
        linked.Node.ContentType.Should().Be(original.Node.Node.ContentType, "a link inherits the canonical node's metadata");
        linked.Node.Mtime.Should().Be(original.Node.Node.Mtime);
        linked.Blob.RefCount.Should().Be(2);
        linked.Partition!.Id.Should().Be(partition.Id);
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == "/vol/sub", "the parent folder is created like an upload's");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");

        var unknown = () => harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/d.bin"), new string('0', 64), content.Length, overwrite: false, mtime: null, contentType: null, ct);
        await unknown.Should().ThrowAsync<BlobNotFoundException>();
    }

    [Fact]
    public async Task LinkAsync_under_dedup_mode_off_reports_BlobNotFound_and_creates_nothing()
    {
        using var harness = NewDedupHarness(out _, out _);
        var content = "do not link me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var sha = original.Node.Blob!.Sha256;

        // ADR-0013: with dedup off, references are not created at all — not even the ones a client asks for
        // explicitly, since they are exactly the rescan-unrecoverable rows the mode exists to avoid.
        harness.DisableDedup();

        var act = () => harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/c.bin"), sha, content.Length, overwrite: false, mtime: null, contentType: null, ct);

        await act.Should().ThrowAsync<BlobNotFoundException>();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/c.bin");
        original.Node.Blob.RefCount.Should().Be(1);
    }

    [Fact]
    public async Task LinkAsync_stores_the_mtime_and_content_type_it_is_given()
    {
        using var harness = NewDedupHarness(out _, out _);
        var content = "link with metadata"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var sha = original.Node.Blob!.Sha256;
        var mtime = new DateTimeOffset(2021, 3, 4, 5, 6, 7, TimeSpan.Zero);

        var (linked, _) = await harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/c.bin"), sha, content.Length, overwrite: false, mtime, "text/plain", ct);

        linked.Node.Mtime.Should().Be(mtime);
        linked.Node.ContentType.Should().Be("text/plain");
        linked.Node.Mtime.Should().NotBe(original.Node.Node.Mtime, "the caller's mtime wins over the holder's");

        // Omitting both still falls back to the holder's, so a caller with nothing to say gets the old shape.
        var (inherited, _) = await harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/d.bin"), sha, content.Length, overwrite: false, mtime: null, contentType: null, ct);

        inherited.Node.Mtime.Should().Be(original.Node.Node.Mtime);
        inherited.Node.ContentType.Should().Be(original.Node.Node.ContentType);
    }

    [Fact]
    public async Task LinkAsync_needs_overwrite_and_then_replaces_the_existing_node()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "link me"u8.ToArray();
        var other = "something else"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", other);
        var sha = original.Node.Blob!.Sha256;

        var refused = () => harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/b.bin"), sha, content.Length, overwrite: false, mtime: null, contentType: null, ct);
        await refused.Should().ThrowAsync<AlreadyExistsException>();

        var (linked, created) = await harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/b.bin"), sha, content.Length, overwrite: true, mtime: null, contentType: null, ct);

        created.Should().BeFalse("an existing node was replaced");
        linked.Blob!.Id.Should().Be(original.Node.Blob.Id);
        linked.Blob.RefCount.Should().Be(2);

        // The overwritten node held its own blob's last live reference, so that blob's object went into the
        // node's trash slot rather than being deleted (FS §7).
        var trashedId = harness.Index.Nodes.Values.Single(n => n.State == NodeState.Trashed).Id;
        adapter.Objects.Should().NotContainKey("vol/b.bin");
        adapter.Objects[$".psps-trash/{trashedId}/b.bin"].Should().Equal(other);
        adapter.Objects["vol/a.bin"].Should().Equal(content);
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LinkAsync_onto_a_node_that_already_references_the_same_blob_is_a_no_op()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "link me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        var (linked, created) = await harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/b.bin"), original.Node.Blob!.Sha256, content.Length, overwrite: true, mtime: null, contentType: null, ct);

        created.Should().BeFalse("nothing was created");
        linked.Node.Id.Should().Be(reference.Node.Node.Id);
        harness.Index.Blobs[original.Node.Blob.Id].RefCount.Should().Be(2, "nothing was added or removed");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
    }

    [Fact]
    public async Task Deleting_a_folder_whose_files_share_one_blob_leaves_nothing_behind()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        await TestSupport.UploadAsync(harness, "/vol/dir/a.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/dir/sub/b.bin", content);

        await harness.DeleteAndRunAsync("/vol/dir", recursive: true, permanent: true, ct);

        harness.Index.Nodes.Values.Select(n => n.Path).Should().NotContain(["/vol/dir", "/vol/dir/a.bin", "/vol/dir/sub", "/vol/dir/sub/b.bin"]);
        harness.Index.Blobs.Should().BeEmpty();
        adapter.Objects.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    /// <summary>The window between "object moved" and "index committed": if the transaction fails, both paths
    /// would otherwise be unreadable — the old canonical row points at an empty location and the promoted
    /// node is still a reference. The move is undone and the ORIGINAL exception propagates.</summary>
    [Fact]
    public async Task A_promotion_whose_transaction_fails_moves_the_object_back()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        // Armed from inside the adapter so the failure lands on the promotion's OWN transaction, after the
        // object has already moved — not on anything before it.
        adapter.ThrowOn = (op, _) =>
        {
            if (op == "move")
            {
                harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");
            }

            return null;
        };

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: true, ct);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Be("index is busy");

        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
        adapter.Objects["vol/a.bin"].Should().Equal(content);
        adapter.Calls.Should().Contain("move vol/b.bin -> vol/a.bin", "the object is put back where the rolled-back index says it is");

        var blob = harness.Index.Blobs[canonical.Node.Blob!.Id];
        blob.ProviderRef.Should().Be("vol/a.bin");
        blob.HolderNodeId.Should().Be(canonical.Node.Node.Id);
        harness.Index.Nodes.Should().ContainKey(canonical.Node.Node.Id);
        harness.Index.Nodes[canonical.Node.Node.Id].BlobId.Should().Be(blob.Id);
        harness.Index.Nodes[reference.Node.Node.Id].IsCanonical.Should().BeFalse();
        partition.UsedBytes.Should().Be(content.Length);
    }

    /// <summary>Trash-then-replace at the upload commit seam (FS §7): the old node's content is safely in
    /// the trash BEFORE the replacement node exists, so nothing at the seam can destroy it.</summary>
    [Fact]
    public async Task A_dedup_overwrite_trashes_the_replaced_content_before_the_new_node_exists()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var shared = "content that already exists"u8.ToArray();
        var doomed = "content only b.bin has"u8.ToArray();

        await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        var replaced = await TestSupport.UploadAsync(harness, "/vol/b.bin", doomed);

        var nodesAtTrash = ObserveNodesWhenTrashing(harness, adapter, "vol/b.bin", "/vol/b.bin");

        await TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        nodesAtTrash.Should().ContainSingle("the old node is still the one at the path when its object moves");
        nodesAtTrash[0].Id.Should().Be(replaced.Node.Node.Id);
        adapter.Objects["vol/a.bin"].Should().Equal(shared);
        adapter.Objects[$".psps-trash/{replaced.Node.Node.Id}/b.bin"].Should().Equal(doomed);
        adapter.Calls.Should().NotContain(c =>
            c.StartsWith("delete ", StringComparison.Ordinal) && !c.Contains(".psps-upload-", StringComparison.Ordinal));
    }

    /// <summary>...and if that one transaction fails, the old node and its object are exactly as they were —
    /// the path never went empty.</summary>
    [Fact]
    public async Task A_dedup_overwrite_whose_transaction_fails_leaves_the_old_node_and_object_intact()
    {
        using var harness = NewDedupHarness(out var partition, out var adapter);
        var shared = "content that already exists"u8.ToArray();
        var doomed = "content only b.bin has"u8.ToArray();

        await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        var replaced = await TestSupport.UploadAsync(harness, "/vol/b.bin", doomed);

        // The committer's EnsureFolderAsync finds /vol already there and opens no transaction of its own, so the
        // removal's transaction is the very first one — and the one that fails.
        harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");

        var act = () => TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        await act.Should().ThrowAsync<InvalidOperationException>();

        harness.Index.Nodes.Should().ContainKey(replaced.Node.Node.Id);
        harness.Index.Nodes[replaced.Node.Node.Id].BlobId.Should().Be(replaced.Node.Blob!.Id);
        harness.Index.Blobs.Should().ContainKey(replaced.Node.Blob.Id);
        adapter.Objects["vol/b.bin"].Should().Equal(doomed, "the old content is never deleted before its replacement commits");
        partition.UsedBytes.Should().Be(shared.Length + doomed.Length);
    }

    [Fact]
    public async Task A_link_overwrite_trashes_the_replaced_content_before_the_new_node_exists()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "link me"u8.ToArray();
        var other = "something else"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var replaced = await TestSupport.UploadAsync(harness, "/vol/b.bin", other);

        var nodesAtTrash = ObserveNodesWhenTrashing(harness, adapter, "vol/b.bin", "/vol/b.bin");

        var (linked, _) = await harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/b.bin"), original.Node.Blob!.Sha256, content.Length, overwrite: true, mtime: null, contentType: null, ct);

        nodesAtTrash.Should().ContainSingle().Which.Id.Should().Be(replaced.Node.Node.Id);
        linked.Blob!.RefCount.Should().Be(2);
        adapter.Objects["vol/a.bin"].Should().Equal(content);
        adapter.Objects[$".psps-trash/{replaced.Node.Node.Id}/b.bin"].Should().Equal(other);
    }

    [Fact]
    public async Task A_failed_link_overwrite_leaves_the_old_node_and_object_intact()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "link me"u8.ToArray();
        var other = "something else"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var replaced = await TestSupport.UploadAsync(harness, "/vol/b.bin", other);

        // LinkAsync's EnsureFolderAsync finds /vol already there and opens no transaction of its own, so the
        // removal's transaction is the very first one — and the one that fails.
        harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");

        var act = () => harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/b.bin"), original.Node.Blob!.Sha256, content.Length, overwrite: true, mtime: null, contentType: null, ct);

        await act.Should().ThrowAsync<InvalidOperationException>();

        harness.Index.Nodes.Should().ContainKey(replaced.Node.Node.Id);
        harness.Index.Nodes[replaced.Node.Node.Id].BlobId.Should().Be(replaced.Node.Blob!.Id);
        adapter.Objects["vol/b.bin"].Should().Equal(other);
        harness.Index.Blobs[original.Node.Blob!.Id].RefCount.Should().Be(1);
    }

    [Fact]
    public async Task A_reference_copy_over_a_destination_trashes_it_before_the_new_node_exists()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "copy me"u8.ToArray();
        var other = "something else"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.txt", content);
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", other);

        var nodesAtTrash = ObserveNodesWhenTrashing(harness, adapter, "vol/b.txt", "/vol/b.txt");

        var copy = await harness.Namespace.CopyNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, ct);

        nodesAtTrash.Should().ContainSingle().Which.Id.Should().Be(destination.Node.Node.Id);
        copy.Blob!.Id.Should().Be(original.Node.Blob!.Id);
        copy.Blob.RefCount.Should().Be(2);
        adapter.Objects["vol/a.txt"].Should().Equal(content);
        adapter.Objects[$".psps-trash/{destination.Node.Node.Id}/b.txt"].Should().Equal(other);
    }

    [Fact]
    public async Task A_failed_reference_copy_over_a_destination_leaves_it_intact()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "copy me"u8.ToArray();
        var other = "something else"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        await TestSupport.UploadAsync(harness, "/vol/a.txt", content);
        var destination = await TestSupport.UploadAsync(harness, "/vol/b.txt", other);

        // CopyAsync's EnsureFolderAsync finds /vol already there and opens no transaction of its own, so the
        // removal's transaction is the very first one — and the one that fails.
        harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");

        var act = () => harness.Namespace.CopyNodeAsync(
            VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: true, ct);

        await act.Should().ThrowAsync<InvalidOperationException>();

        harness.Index.Nodes.Should().ContainKey(destination.Node.Node.Id);
        harness.Index.Nodes[destination.Node.Node.Id].BlobId.Should().Be(destination.Node.Blob!.Id);
        adapter.Objects["vol/b.txt"].Should().Equal(other);
    }

    /// <summary>Ruling (i) / I3: a transfer can leave a DIFFERENT provider hash behind — S3's
    /// <c>CopyObject</c> rewrites a multipart object as a single part whose ETag is a plain MD5 — so an
    /// adapter that reports one has its value written to the blob row in the same transaction that repoints
    /// <c>provider_ref</c>. Without this the scrub would compare M8's live hash against a value the move
    /// itself invalidated (DS §7.2).</summary>
    [Fact]
    public async Task A_rename_records_the_provider_hash_the_move_reports()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "rename me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        adapter.ProviderHash = "0123abcd";
        adapter.ProviderHashKindOnPut = "composite-etag";
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var etagAtCompletion = harness.Index.Blobs[uploaded.Node.Blob!.Id].ETag;

        adapter.TransferProviderHash = "deadbeef";
        adapter.TransferProviderHashKind = "md5";

        await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.bin"), VirtualPath.Parse("/vol/z.bin"), overwrite: false, ct);

        var blob = harness.Index.Blobs[uploaded.Node.Blob!.Id];
        blob.ProviderRef.Should().Be("vol/z.bin");
        blob.ProviderHash.Should().Be("deadbeef");
        blob.ProviderHashKind.Should().Be("md5", "both fields move together or neither does (ADR-0016)");
        blob.ETag.Should().Be(etagAtCompletion, "a move never changes the client-visible ETag (FS §6.4)");
    }

    /// <summary>The other half of the contract: null means "unchanged", not "wipe it". LocalFs's rename
    /// never touches the bytes and reports nothing, so the hash recorded at completion survives.</summary>
    [Fact]
    public async Task A_rename_keeps_the_provider_hash_when_the_move_reports_none()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var ct = TestContext.Current.CancellationToken;

        adapter.ProviderHash = "0123abcd";
        adapter.ProviderHashKindOnPut = "composite-etag";
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.bin", "rename me"u8.ToArray());

        await harness.Namespace.MoveNodeAsync(
            VirtualPath.Parse("/vol/a.bin"), VirtualPath.Parse("/vol/z.bin"), overwrite: false, ct);

        var blob = harness.Index.Blobs[uploaded.Node.Blob!.Id];
        blob.ProviderHash.Should().Be("0123abcd");
        blob.ProviderHashKind.Should().Be("composite-etag");
    }

    /// <summary>A promotion's move is the same transfer and takes the same rule — and it is the one that
    /// runs behind the caller's back, on a delete, so a stale hash here would never be noticed.</summary>
    [Fact]
    public async Task A_promotion_records_the_provider_hash_the_move_reports()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "shared bytes"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        adapter.ProviderHash = "0123abcd";
        adapter.ProviderHashKindOnPut = "composite-etag";
        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        adapter.TransferProviderHash = "deadbeef";
        adapter.TransferProviderHashKind = "md5";

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: true, ct);

        var blob = harness.Index.Blobs[canonical.Node.Blob!.Id];
        blob.ProviderRef.Should().Be("vol/b.bin");
        blob.ProviderHash.Should().Be("deadbeef");
        blob.ProviderHashKind.Should().Be("md5");
    }

    /// <summary>Records the live nodes sitting at <paramref name="virtualPath"/> at the exact moment the
    /// adapter is asked to move <paramref name="providerPath"/> into the trash. Trash-then-replace means the
    /// list must hold the node being REPLACED: its content is in the trash before the new node exists.</summary>
    private static List<Node> ObserveNodesWhenTrashing(
        ServiceTestHarness harness,
        InMemoryAdapter adapter,
        string providerPath,
        string virtualPath)
    {
        var seen = new List<Node>();
        adapter.ThrowOn = (op, path) =>
        {
            if (op == "move" && string.Equals(path.Value, providerPath, StringComparison.Ordinal))
            {
                seen.AddRange(harness.Index.Nodes.Values.Where(n => n.Path == virtualPath && n.State == NodeState.Live));
            }

            return null;
        };

        return seen;
    }
}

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

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, ct);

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

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, ct);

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

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/b.bin"), recursive: false, ct);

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

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/b.bin"), recursive: false, ct);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, ct);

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

        var copy = await harness.Namespace.CopyAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, ct);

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

        var copy = await harness.Namespace.CopyAsync(VirtualPath.Parse("/vol/a.txt"), VirtualPath.Parse("/vol/b.txt"), overwrite: false, ct);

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

        var moved = await harness.Namespace.MoveAsync(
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

        await harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/a.bin"), VirtualPath.Parse("/vol/z.bin"), overwrite: false, ct);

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
        harness.Index.Blobs[canonical.Node.Blob.Id].RefCount.Should().Be(1, "b.bin stopped referencing it");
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
        oldBlob.RefCount.Should().Be(1);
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

        var linked = await harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/sub/c.bin"), sha, content.Length, overwrite: false, ct);

        linked.Blob!.Id.Should().Be(original.Node.Blob.Id);
        linked.Node.IsCanonical.Should().BeFalse();
        linked.Blob.RefCount.Should().Be(2);
        linked.Partition!.Id.Should().Be(partition.Id);
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == "/vol/sub", "the parent folder is created like an upload's");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");

        var unknown = () => harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/d.bin"), new string('0', 64), content.Length, overwrite: false, ct);
        await unknown.Should().ThrowAsync<BlobNotFoundException>();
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

        var refused = () => harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/b.bin"), sha, content.Length, overwrite: false, ct);
        await refused.Should().ThrowAsync<AlreadyExistsException>();

        var linked = await harness.Namespace.LinkAsync(VirtualPath.Parse("/vol/b.bin"), sha, content.Length, overwrite: true, ct);

        linked.Blob!.Id.Should().Be(original.Node.Blob.Id);
        linked.Blob.RefCount.Should().Be(2);
        adapter.Objects.Should().NotContainKey("vol/b.bin", "the overwritten node held that blob's last reference");
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/a.bin");
    }

    [Fact]
    public async Task LinkAsync_onto_a_node_that_already_references_the_same_blob_is_a_no_op()
    {
        using var harness = NewDedupHarness(out _, out var adapter);
        var content = "link me"u8.ToArray();
        var ct = TestContext.Current.CancellationToken;

        var original = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);

        var linked = await harness.Namespace.LinkAsync(
            VirtualPath.Parse("/vol/b.bin"), original.Node.Blob!.Sha256, content.Length, overwrite: true, ct);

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

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/dir"), recursive: true, ct);

        harness.Index.Nodes.Values.Select(n => n.Path).Should().NotContain(["/vol/dir", "/vol/dir/a.bin", "/vol/dir/sub", "/vol/dir/sub/b.bin"]);
        harness.Index.Blobs.Should().BeEmpty();
        adapter.Objects.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }
}

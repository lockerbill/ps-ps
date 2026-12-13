using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class PartitionServiceTests
{
    [Fact]
    public async Task AddAsync_validates_the_config_schema()
    {
        var harness = new ServiceTestHarness();
        var create = new PartitionCreate("p1", "fake", null, [], null, null); // missing required "path"

        var act = () => harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task AddAsync_rejects_an_unknown_provider()
    {
        var harness = new ServiceTestHarness();
        var create = new PartitionCreate("p1", "nope", null, [], null, null);

        var act = () => harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task AddAsync_rejects_a_duplicate_name()
    {
        var harness = new ServiceTestHarness();
        var create = new PartitionCreate("p1", "fake", null, new JsonObject { ["path"] = "/mnt/x" }, null, null);
        await harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        var act = () => harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task AddAsync_encrypts_secret_fields_and_checks_health_and_root_and_quota()
    {
        var adapter = new InMemoryAdapter { CapacityBytes = 5000 };
        var factory = new FakeAdapterFactory("fake", adapter);
        var harness = new ServiceTestHarness(factory);
        var create = new PartitionCreate("p1", "fake", null, new JsonObject { ["path"] = "/mnt/x", ["secret"] = "sh-sh" }, null, null);

        var partition = await harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        adapter.Calls.Should().Contain("health");
        adapter.Calls.Should().Contain("ensure-folder ");
        adapter.Calls.Should().Contain("quota");
        partition.CapacityBytes.Should().Be(5000);
        partition.HealthOk.Should().BeTrue();
        partition.HealthCheckedAt.Should().Be(harness.Clock.UtcNow);
        partition.Root.Should().Be("ps-ps");

        var stored = JsonNode.Parse(partition.ConfigJson)!.AsObject();
        stored["path"]!.GetValue<string>().Should().Be("/mnt/x");
        var protectedSecret = stored["secret"]!.GetValue<string>();
        protectedSecret.Should().NotBe("sh-sh");
        harness.Protector.IsProtected(protectedSecret).Should().BeTrue();
        harness.Protector.Unprotect(protectedSecret).Should().Be("sh-sh");
    }

    [Fact]
    public async Task AddAsync_copies_config_capacityBytes_into_the_override()
    {
        var harness = new ServiceTestHarness();
        var create = new PartitionCreate("p1", "fake", null, new JsonObject { ["path"] = "/mnt/x", ["capacityBytes"] = 999L }, null, null);

        var partition = await harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        partition.CapacityOverrideBytes.Should().Be(999);
    }

    [Fact]
    public async Task AddAsync_throws_PartitionUnavailable_when_the_health_check_fails()
    {
        var adapter = new InMemoryAdapter { HealthOk = false, HealthError = "down" };
        var factory = new FakeAdapterFactory("fake", adapter);
        var harness = new ServiceTestHarness(factory);
        var create = new PartitionCreate("p1", "fake", null, new JsonObject { ["path"] = "/mnt/x" }, null, null);

        var act = () => harness.Partitions.AddAsync(create, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
    }

    [Fact]
    public async Task RemoveAsync_refuses_when_blobs_exist_unless_forced()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        var act = () => harness.Partitions.RemoveAsync(partition.Id, force: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task RemoveAsync_with_force_abandons_blobs_marks_nodes_missing_and_invalidates_the_adapter()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        await harness.Partitions.RemoveAsync(partition.Id, force: true, TestContext.Current.CancellationToken);

        harness.Index.Partitions.Should().NotContainKey(partition.Id);
        harness.Index.Blobs.Should().NotContainKey(uploaded.Node.Blob!.Id);
        var node = harness.Index.Nodes[uploaded.Node.Node.Id];
        node.State.Should().Be(NodeState.Missing);
        node.BlobId.Should().BeNull();
        adapter.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task RemoveAsync_with_force_cleans_up_a_blob_whose_holder_node_is_already_missing()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        // Simulate a holder that is already Missing (e.g. left over from some earlier reconciliation) while
        // it still carries the BlobId — StreamByPartitionAsync must still find and clear this blob, unlike
        // the old live-files-only enumeration which would silently skip it and leave partitions.DeleteAsync
        // to fail against the FK.
        var node = harness.Index.Nodes[uploaded.Node.Node.Id];
        node.State = NodeState.Missing;

        await harness.Partitions.RemoveAsync(partition.Id, force: true, TestContext.Current.CancellationToken);

        harness.Index.Partitions.Should().NotContainKey(partition.Id);
        harness.Index.Blobs.Should().NotContainKey(uploaded.Node.Blob!.Id);
        node.BlobId.Should().BeNull();
    }

    [Fact]
    public async Task RemoveAsync_with_force_clears_every_reference_to_a_shared_blob()
    {
        var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        var content = "shared bytes"u8.ToArray();

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", content);
        var reference1 = await TestSupport.UploadAsync(harness, "/vol/b.bin", content);
        var reference2 = await TestSupport.UploadAsync(harness, "/vol/c.bin", content);
        harness.Index.Blobs.Should().ContainSingle("the three paths share one blob");
        harness.Index.Blobs[canonical.Node.Blob!.Id].RefCount.Should().Be(3);

        await harness.Partitions.RemoveAsync(partition.Id, force: true, TestContext.Current.CancellationToken);

        // Every referencing node has to let go before the blob row can be deleted: nodes.blob_id -> blobs.id
        // is a non-deferrable RESTRICT FK, so a reference left behind used to turn this into a raw
        // DbUpdateException and a half-dismantled partition.
        harness.Index.Partitions.Should().NotContainKey(partition.Id);
        harness.Index.Blobs.Should().NotContainKey(canonical.Node.Blob.Id);

        foreach (var nodeId in new[] { canonical.Node.Node.Id, reference1.Node.Node.Id, reference2.Node.Node.Id })
        {
            var node = harness.Index.Nodes[nodeId];
            node.State.Should().Be(NodeState.Missing);
            node.BlobId.Should().BeNull();
            node.IsCanonical.Should().BeFalse();
        }
    }

    /// <summary>FS §4.2 + FS §7 (task-4-brief.md step 6): force-removing a partition abandons its blobs, but
    /// a TRASHED node is not a live file whose object went missing — it is a deleted file waiting out its
    /// retention, and flattening it to <c>Missing</c> would drop it out of the trash listing and out of the
    /// purge job, stranding the row for ever. So the trash columns and <c>state = trashed</c> survive; only
    /// the blob link goes, because <c>blobs.partition_id</c> is a RESTRICT FK on the partition being
    /// deleted. What is left is an entry you can still see and still purge, but no longer restore.</summary>
    [Fact]
    public async Task RemoveAsync_with_force_leaves_a_trashed_node_in_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/gone.txt", "bytes"u8.ToArray());
        var nodeId = uploaded.Node.Node.Id;

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.txt"), recursive: false, permanent: false, ct);
        var trashedAt = harness.Index.Nodes[nodeId].TrashedAt;

        await harness.Partitions.RemoveAsync(partition.Id, force: true, ct);

        var node = harness.Index.Nodes[nodeId];
        node.State.Should().Be(NodeState.Trashed, "a trashed node is not a live file whose object vanished");
        node.TrashedAt.Should().Be(trashedAt);
        node.TrashOriginalPath.Should().Be("/vol/gone.txt");
        node.TrashReason.Should().Be(TrashReasons.Delete);
        node.TrashProviderRef.Should().NotBeNull("it is still the holder of record for a slot nobody can reach");
        node.BlobId.Should().BeNull("blobs.partition_id is a RESTRICT FK, so the blob row went with the partition");
        node.IsCanonical.Should().BeFalse();

        // It is still an entry: listable, and purgeable.
        var page = await harness.Trash.ListAsync(new TrashListOptions(), ct);
        var entry = page.Items.Should().ContainSingle().Subject;
        entry.Node.Id.Should().Be(nodeId);
        entry.Blob.Should().BeNull();
        entry.Partition.Should().BeNull();
    }

    /// <summary>...but not restorable: there is no partition left to read the object from, so the restore is
    /// a 503 <c>PartitionUnavailable</c> rather than a live row pointing at nothing.</summary>
    [Fact]
    public async Task A_trashed_entry_on_a_force_removed_partition_cannot_be_restored()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/gone.txt", "bytes"u8.ToArray());
        var nodeId = uploaded.Node.Node.Id;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.txt"), recursive: false, permanent: false, ct);
        await harness.Partitions.RemoveAsync(partition.Id, force: true, ct);

        var act = () => harness.Trash.RestoreAsync(new RestoreRequest(nodeId), ct);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
        harness.Index.Nodes[nodeId].State.Should().Be(NodeState.Trashed, "a refused restore changes nothing");
    }

    /// <summary>...and <c>--overwrite</c> does not buy its way past the refusal. The reachability check runs
    /// BEFORE the destination is touched, so a caller who asks to restore an unrestorable entry over a live
    /// file gets the 503 and keeps the file — the earlier ordering trashed the destination first and then
    /// threw, costing them both.</summary>
    [Fact]
    public async Task A_refused_restore_with_overwrite_does_not_trash_the_live_destination()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var doomed = harness.AddPartition("p1");
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/gone.txt", "bytes"u8.ToArray());
        var nodeId = uploaded.Node.Node.Id;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.txt"), recursive: false, permanent: false, ct);
        await harness.Partitions.RemoveAsync(doomed.Id, force: true, ct);

        // A live file back at the very path the unrestorable entry came from, on a partition that is still here.
        harness.AddPartition("p2");
        var occupant = await TestSupport.UploadAsync(harness, "/vol/gone.txt", "still here"u8.ToArray());
        var occupantId = occupant.Node.Node.Id;
        var trashedBefore = (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Count;

        var act = () => harness.Trash.RestoreAsync(new RestoreRequest(nodeId, ToPath: null, Overwrite: true), ct);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
        harness.Index.Nodes[occupantId].State.Should().Be(NodeState.Live, "the file in the way must survive a refused restore");
        harness.Index.Nodes[occupantId].TrashedAt.Should().BeNull();
        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Count
            .Should().Be(trashedBefore, "nothing new went to the trash");
    }

    /// <summary>...and purging it is index-only: there is nothing to delete on a provider that is no longer
    /// registered, and the blob row it used to reference went with the partition.</summary>
    [Fact]
    public async Task A_trashed_entry_on_a_force_removed_partition_purges_without_touching_an_adapter()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/gone.txt", "bytes"u8.ToArray());
        var nodeId = uploaded.Node.Node.Id;
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.txt"), recursive: false, permanent: false, ct);
        await harness.Partitions.RemoveAsync(partition.Id, force: true, ct);
        adapter.Calls.Clear();

        await harness.Trash.PurgeAsync(nodeId, ct);

        harness.Index.Nodes.Should().NotContainKey(nodeId);
        harness.Index.Blobs.Should().NotContainKey(uploaded.Node.Blob!.Id);
        adapter.Calls.Should().BeEmpty("the partition is gone; there is nothing to ask a provider to delete");
        (await harness.Trash.ListAsync(new TrashListOptions(), ct)).Items.Should().BeEmpty();
    }

    [Fact]
    public async Task RemoveAsync_throws_NotFound_for_an_unknown_partition()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Partitions.RemoveAsync("does-not-exist", force: false, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public void Redact_replaces_secret_fields_with_asterisks()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        partition.ConfigJson = """{"path":"/mnt/x","secret":"enc:v1:abc"}""";

        var redacted = harness.Partitions.Redact(partition);

        redacted["path"]!.GetValue<string>().Should().Be("/mnt/x");
        redacted["secret"]!.GetValue<string>().Should().Be("***");
    }

    [Fact]
    public void Redact_replaces_every_field_when_the_provider_is_unknown()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        partition.Provider = "provider-that-was-removed";
        partition.ConfigJson = """{"path":"/mnt/x","secret":"enc:v1:abc","token":"plaintext"}""";

        var redacted = harness.Partitions.Redact(partition);

        // No schema means no way to tell a secret from a plain field: nothing is returned in the clear, and
        // the stored ciphertext is not returned either.
        redacted.Should().HaveCount(3);
        redacted["path"]!.GetValue<string>().Should().Be("***");
        redacted["secret"]!.GetValue<string>().Should().Be("***");
        redacted["token"]!.GetValue<string>().Should().Be("***");
        redacted.ToJsonString().Should().NotContain("enc:v1:");
    }
}

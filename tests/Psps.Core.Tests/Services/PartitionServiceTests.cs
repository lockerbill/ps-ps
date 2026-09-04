using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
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

using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class UploadServiceTests
{
    [Fact]
    public async Task PutAsync_writes_to_a_temp_object_then_moves_it_into_place()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "hello world"u8.ToArray();

        var outcome = await TestSupport.UploadAsync(harness, "/vol/dir/file.txt", content);

        outcome.Created.Should().BeTrue();
        outcome.Node.Node.Path.Should().Be("/vol/dir/file.txt");
        outcome.Node.Node.Size.Should().Be(content.Length);
        outcome.Node.Node.ContentType.Should().Be("application/octet-stream");
        outcome.Node.Node.IsCanonical.Should().BeTrue();
        outcome.Node.Node.Kind.Should().Be(NodeKind.File);

        outcome.Node.Blob.Should().NotBeNull();
        outcome.Node.Blob!.Sha256.Should().Be(Convert.ToHexStringLower(SHA256.HashData(content)));
        outcome.Node.Blob.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(content)));
        outcome.Node.Blob.ETag.Should().Be($"\"{outcome.Node.Blob.Md5}\"");
        outcome.Node.Blob.PartitionId.Should().Be(partition.Id);

        partition.UsedBytes.Should().Be(content.Length);

        var putCall = adapter.Calls.Should().ContainSingle(c => c.StartsWith("put vol/dir/.psps-upload-", StringComparison.Ordinal)).Subject;
        var moveCall = adapter.Calls.Should().ContainSingle(c => c.StartsWith("move vol/dir/.psps-upload-", StringComparison.Ordinal)).Subject;
        adapter.Calls.IndexOf(putCall).Should().BeLessThan(adapter.Calls.IndexOf(moveCall));
        moveCall.Should().EndWith("-> vol/dir/file.txt");
        adapter.Objects.Should().ContainKey("vol/dir/file.txt");
        adapter.Objects.Should().NotContainKey(putCall["put ".Length..]);
    }

    [Fact]
    public async Task PutAsync_rejects_a_file_at_the_root_or_volume_level()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var rootAct = () => TestSupport.UploadAsync(harness, "/", "x"u8.ToArray());
        var volumeAct = () => TestSupport.UploadAsync(harness, "/vol", "x"u8.ToArray());

        // "/" parses to VirtualPath.Root; Parse("/vol") is volume-depth (1) — both must be rejected before
        // any adapter/index work happens.
        (await volumeAct.Should().ThrowAsync<InvalidPathException>()).Which.Reason.Should().Be("FileAtRoot");
        await rootAct.Should().ThrowAsync<InvalidPathException>();
    }

    [Fact]
    public async Task PutAsync_with_FailIfExists_throws_PreconditionFailed_when_a_live_node_exists()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "one"u8.ToArray());

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "two"u8.ToArray(), failIfExists: true);

        await act.Should().ThrowAsync<PreconditionFailedException>();
    }

    [Fact]
    public async Task PutAsync_throws_Conflict_when_the_path_is_an_existing_folder()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        var act = () => TestSupport.UploadAsync(harness, "/vol/dir", "x"u8.ToArray());

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task PutAsync_overwrite_deletes_the_old_object_and_adjusts_UsedBytes_and_reports_not_created()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var first = await TestSupport.UploadAsync(harness, "/vol/file.txt", "one two three"u8.ToArray());
        var oldRef = first.Node.Blob!.ProviderRef;

        var second = await TestSupport.UploadAsync(harness, "/vol/file.txt", "four"u8.ToArray());

        second.Created.Should().BeFalse();
        second.Node.Node.Id.Should().Be(first.Node.Node.Id);
        second.Node.Node.Size.Should().Be(4);
        partition.UsedBytes.Should().Be(4);
        adapter.Calls.Should().Contain($"delete {oldRef}");
        adapter.Objects["vol/file.txt"].Should().Equal("four"u8.ToArray());
        harness.Index.Blobs.Should().NotContainKey(first.Node.Blob.Id);
        harness.Index.Blobs.Should().ContainKey(second.Node.Blob!.Id);
    }

    [Fact]
    public async Task PutAsync_checksum_mismatch_deletes_the_temp_object_and_records_nothing()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray(), expectedSha256: new string('0', 64));

        await act.Should().ThrowAsync<ChecksumMismatchException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.Index.Blobs.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task PutAsync_short_body_deletes_the_temp_object_and_throws_Validation()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var shortStream = new MemoryStream("short"u8.ToArray());

        var request = new PutRequest(VirtualPath.Parse("/vol/file.txt"), shortStream, 100, null, null, null, null, false);
        var act = () => harness.Upload.PutAsync(request, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
        adapter.Objects.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
    }

    [Fact]
    public async Task PutAsync_with_override_to_a_readonly_partition_throws_PartitionReadOnly()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("ro", state: PartitionState.ReadOnly);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray(), partitionOverride: "ro");

        await act.Should().ThrowAsync<PartitionReadOnlyException>();
    }

    [Fact]
    public async Task PutAsync_when_no_partition_fits_throws_InsufficientStorage_with_rejected_details()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("tiny", capacityBytes: 10, headroomBytes: 0);
        var content = new byte[100];

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", content);

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        exception.Which.Details.Should().ContainKey("rejected");
        var rejected = (System.Collections.IEnumerable)exception.Which.Details!["rejected"]!;
        rejected.Cast<object>().Should().ContainSingle();
    }

    [Fact]
    public async Task PutAsync_deletes_the_temp_object_when_the_adapter_put_throws()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        adapter.ThrowOn = (op, path) => op == "put" ? new IOException("disk full") : null;

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());

        await act.Should().ThrowAsync<IOException>();
        adapter.Calls.Should().Contain(c => c.StartsWith("stat vol/.psps-upload-", StringComparison.Ordinal));
    }
}

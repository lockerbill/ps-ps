using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class DownloadServiceTests
{
    [Fact]
    public async Task OpenAsync_full_download_returns_the_whole_content()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var content = "0123456789"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/file.txt", content);

        await using var result = await harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), null, TestContext.Current.CancellationToken);

        result.IsPartial.Should().BeFalse();
        result.Start.Should().Be(0);
        result.Length.Should().Be(content.Length);
        result.TotalSize.Should().Be(content.Length);
        using var reader = new StreamReader(result.Content);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("0123456789");
    }

    [Fact]
    public async Task OpenAsync_range_returns_only_the_requested_bytes()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var content = "0123456789"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/file.txt", content);

        await using var result = await harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(2, 5), TestContext.Current.CancellationToken);

        result.IsPartial.Should().BeTrue();
        result.Start.Should().Be(2);
        result.Length.Should().Be(4);
        result.TotalSize.Should().Be(content.Length);
        using var reader = new StreamReader(result.Content);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("2345");
    }

    [Fact]
    public async Task OpenAsync_range_with_no_end_reads_to_the_end_and_clamps()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var content = "0123456789"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/file.txt", content);

        await using var result = await harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(8, 999), TestContext.Current.CancellationToken);

        result.Start.Should().Be(8);
        result.Length.Should().Be(2);
        using var reader = new StreamReader(result.Content);
        (await reader.ReadToEndAsync(TestContext.Current.CancellationToken)).Should().Be("89");
    }

    [Fact]
    public async Task OpenAsync_throws_RangeNotSatisfiable_when_start_is_beyond_the_size()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "01234"u8.ToArray());

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(100, null), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<RangeNotSatisfiableException>();
    }

    [Fact]
    public async Task OpenAsync_throws_RangeNotSatisfiable_when_end_is_before_start()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "01234"u8.ToArray());

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(3, 1), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<RangeNotSatisfiableException>();
    }

    [Fact]
    public async Task OpenAsync_RangeNotSatisfiable_carries_the_blob_size_in_Details()
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "01234"u8.ToArray());

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(100, null), TestContext.Current.CancellationToken);

        var exception = await act.Should().ThrowAsync<RangeNotSatisfiableException>();
        exception.Which.Details.Should().NotBeNull();
        exception.Which.Details.Should().ContainKey("size").WhoseValue.Should().Be(5L);
    }

    [Fact]
    public async Task OpenAsync_throws_Conflict_when_the_path_is_a_folder()
    {
        var harness = new ServiceTestHarness();
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/dir"), TestContext.Current.CancellationToken);

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/dir"), null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task OpenAsync_throws_NotFound_when_missing()
    {
        var harness = new ServiceTestHarness();

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/missing.txt"), null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task OpenAsync_throws_PartitionUnavailable_when_the_partition_is_disabled()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "x"u8.ToArray());
        partition.State = PartitionState.Disabled;

        var act = () => harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), null, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
    }

    [Fact]
    public async Task OpenAsync_stream_that_ends_early_flags_the_blob_and_throws_TruncatedContent()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var upload = await TestSupport.UploadAsync(harness, "/vol/file.txt", "0123456789"u8.ToArray());
        adapter.TruncateReadsTo = 4; // the provider object no longer holds what the index says it does

        await using var result = await harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), null, TestContext.Current.CancellationToken);
        using var sink = new MemoryStream();
        var act = () => result.Content.CopyToAsync(sink, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<TruncatedContentException>();

        var blob = harness.Index.Blobs[upload.Node.Blob!.Id];
        blob.VerifyStatus.Should().Be(VerifyStatus.SizeMismatch);
        blob.VerifyDetail.Should().Be("download returned 4 of 10 bytes");
        blob.LastVerifiedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task OpenAsync_over_a_NodeInfo_returns_what_the_path_overload_returns()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        var content = "0123456789"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/file.txt", content);
        var info = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), ct);

        await using var byPath = await harness.Download.OpenAsync(VirtualPath.Parse("/vol/file.txt"), new ByteRange(2, 5), ct);
        await using var byNode = await harness.Download.OpenAsync(info, new ByteRange(2, 5), ct);

        byNode.Node.Node.Id.Should().Be(byPath.Node.Node.Id);
        byNode.Start.Should().Be(byPath.Start);
        byNode.Length.Should().Be(byPath.Length);
        byNode.TotalSize.Should().Be(byPath.TotalSize);
        byNode.IsPartial.Should().Be(byPath.IsPartial);

        using var reader = new StreamReader(byNode.Content);
        (await reader.ReadToEndAsync(ct)).Should().Be("2345");
    }

    [Fact]
    public async Task OpenAsync_over_a_NodeInfo_whose_node_is_trashed_throws_NotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "0123456789"u8.ToArray());
        var info = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), ct);

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/file.txt"), recursive: false, permanent: false, ct);

        // A NodeInfo is a snapshot the caller carries: a share resolved a moment ago must not still stream a
        // file that has since gone to the trash.
        var trashed = new NodeInfo(harness.Index.Nodes[info.Node.Id], info.Blob, info.Partition);
        var act = () => harness.Download.OpenAsync(trashed, null, ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>ADR-0034: the caller's snapshot still says "live" — it was taken before the trash — so a
    /// check of the snapshot alone would open the stale provider ref. The node is re-read by id first, and
    /// nothing is read from the provider.</summary>
    [Fact]
    public async Task Opening_a_stale_snapshot_of_a_trashed_node_is_NotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "0123456789"u8.ToArray());
        var snapshot = Snapshot(await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), ct));

        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/file.txt"), recursive: false, permanent: false, ct);
        snapshot.Node.State.Should().Be(NodeState.Live, "the snapshot was taken before the trash");

        var adapter = harness.AdapterFor(partition);
        adapter.Calls.Clear();

        var act = () => harness.Download.OpenAsync(snapshot, null, ct);

        await act.Should().ThrowAsync<NotFoundException>();
        adapter.Calls.Should().NotContain(c => c.StartsWith("read ", StringComparison.Ordinal));
    }

    /// <summary>ADR-0034: the node is still live, but it no longer holds the blob the caller checked its
    /// conditions and range against, so the snapshot names content that is no longer there.</summary>
    [Fact]
    public async Task Opening_a_snapshot_whose_node_now_holds_a_different_blob_is_NotFound()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/a.txt", "aaaaaaaaaa"u8.ToArray());
        var other = await TestSupport.UploadAsync(harness, "/vol/b.txt", "bbbbbbbbbb"u8.ToArray());
        var snapshot = Snapshot(await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/a.txt"), ct));

        harness.Index.Nodes[snapshot.Node.Id].BlobId = other.Node.Blob!.Id;

        var adapter = harness.AdapterFor(partition);
        adapter.Calls.Clear();

        var act = () => harness.Download.OpenAsync(snapshot, null, ct);

        await act.Should().ThrowAsync<NotFoundException>();
        adapter.Calls.Should().NotContain(c => c.StartsWith("read ", StringComparison.Ordinal));
    }

    /// <summary>ADR-0034: the snapshot's partition row is as old as the snapshot, and an <c>UploadPartCopy</c>
    /// can hold one for as long as it waits for its upload's lock. A partition disabled in that time serves
    /// nothing (FS §4.2), so the state checked is the index's, not the snapshot's.</summary>
    [Fact]
    public async Task Opening_a_snapshot_whose_partition_was_disabled_since_is_PartitionUnavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/vol/file.txt", "0123456789"u8.ToArray());
        var stat = await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), ct);
        var snapshot = Snapshot(stat) with
        {
            Partition = new Partition
            {
                Id = partition.Id,
                Name = partition.Name,
                Provider = partition.Provider,
                State = partition.State,
                ConfigJson = partition.ConfigJson,
                CreatedAt = partition.CreatedAt,
                UpdatedAt = partition.UpdatedAt,
            },
        };

        partition.State = PartitionState.Disabled;
        snapshot.Partition!.State.Should().Be(PartitionState.Active, "the snapshot was taken before the disable");

        var adapter = harness.AdapterFor(partition);
        adapter.Calls.Clear();

        var act = () => harness.Download.OpenAsync(snapshot, null, ct);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
        adapter.Calls.Should().NotContain(c => c.StartsWith("read ", StringComparison.Ordinal));
    }

    /// <summary>ADR-0034: a blob migrated to another partition after the snapshot was taken keeps its id, so
    /// the snapshot still names it — and its bytes are read where the index now says they live.</summary>
    [Fact]
    public async Task Opening_a_snapshot_of_a_blob_migrated_since_reads_from_its_new_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        var oldAdapter = new InMemoryAdapter();
        var newAdapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(
            new FakeAdapterFactory("fake-old", oldAdapter),
            new FakeAdapterFactory("fake-new", newAdapter));
        harness.AddPartition("old", provider: "fake-old");
        var content = "0123456789"u8.ToArray();
        await TestSupport.UploadAsync(harness, "/vol/file.txt", content);
        var snapshot = Snapshot(await harness.Namespace.StatAsync(VirtualPath.Parse("/vol/file.txt"), ct));

        // The migration, as the index sees it: same blob id, new partition, new provider ref.
        var target = harness.AddPartition("new", provider: "fake-new");
        var moved = await newAdapter.PutAsync(
            ProviderPath.Parse("/ps-ps/vol/file.txt"), new MemoryStream(content), content.Length, new PutOptions(), ct);
        var blob = harness.Index.Blobs[snapshot.Blob!.Id];
        blob.PartitionId = target.Id;
        blob.ProviderRef = moved.Ref.Json;
        oldAdapter.Calls.Clear();
        newAdapter.Calls.Clear();

        await using var result = await harness.Download.OpenAsync(snapshot, null, ct);
        using var sink = new MemoryStream();
        await result.Content.CopyToAsync(sink, ct);

        sink.ToArray().Should().Equal(content);
        newAdapter.Calls.Should().Contain(c => c.StartsWith("read ", StringComparison.Ordinal));
        oldAdapter.Calls.Should().NotContain(c => c.StartsWith("read ", StringComparison.Ordinal));
        result.Node.Partition!.Id.Should().Be(target.Id);
    }

    /// <summary>The in-memory index hands out its own <see cref="Node"/> instances, so a real snapshot has to
    /// be a copy: what a caller holding a <see cref="NodeInfo"/> across an await actually has.</summary>
    private static NodeInfo Snapshot(NodeInfo info) =>
        info with
        {
            Node = new Node
            {
                Id = info.Node.Id,
                ParentId = info.Node.ParentId,
                Name = info.Node.Name,
                Kind = info.Node.Kind,
                Path = info.Node.Path,
                State = info.Node.State,
                Size = info.Node.Size,
                ContentType = info.Node.ContentType,
                Mtime = info.Node.Mtime,
                CreatedAt = info.Node.CreatedAt,
                UpdatedAt = info.Node.UpdatedAt,
                BlobId = info.Node.BlobId,
                IsCanonical = info.Node.IsCanonical,
                UserMetaJson = info.Node.UserMetaJson,
            },
        };
}

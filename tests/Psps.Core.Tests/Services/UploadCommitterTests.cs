using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>DS §6.1 steps 7-10, exercised through the single-shot pipeline that now shares them with
/// resumable uploads.</summary>
public sealed class UploadCommitterTests
{
    [Fact]
    public async Task Same_content_re_upload_updates_metadata_only_and_keeps_the_original_blob()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "the same bytes"u8.ToArray();

        var first = await TestSupport.UploadAsync(harness, "/vol/dir/file.txt", content, contentType: "text/plain");
        adapter.Calls.Clear();

        var mtime = new DateTimeOffset(2026, 5, 4, 3, 2, 1, TimeSpan.Zero);
        var second = await TestSupport.UploadAsync(harness, "/vol/dir/file.txt", content, contentType: "text/markdown", mtime: mtime);

        second.Created.Should().BeFalse();
        second.Node.Blob!.Id.Should().Be(first.Node.Blob!.Id, "step 7 never replaces a blob whose (sha256, size) already match");
        second.Node.Node.Id.Should().Be(first.Node.Node.Id);
        second.Node.Node.ContentType.Should().Be("text/markdown");
        second.Node.Node.Mtime.Should().Be(mtime);

        partition.UsedBytes.Should().Be(content.Length, "nothing new was stored");
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);

        // The freshly uploaded copy is deleted and the object at the final path is never touched.
        adapter.Objects.Keys.Should().ContainSingle().Which.Should().Be("vol/dir/file.txt");
        adapter.Calls.Should().NotContain(c => c.StartsWith("move ", StringComparison.Ordinal));
        adapter.Calls.Should().Contain(c => c.StartsWith("delete vol/dir/.psps-upload-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Dedup_hit_drops_the_new_copy_and_creates_a_reference_node()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var content = "shared content"u8.ToArray();

        // Stands in for M3 task 5's BlobService.
        var existingBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(content)),
            Md5 = Convert.ToHexStringLower(MD5.HashData(content)),
            Size = content.Length,
            ETag = "\"etag\"",
            PartitionId = partition.Id,
            ProviderRef = "vol/dir/original.txt",
            HolderNodeId = Id.New(Id.Node),
            RefCount = 1,
            CreatedAt = harness.Clock.UtcNow,
        };

        var policy = new RecordingDedupPolicy(harness, existingBlob);
        harness.Dedup = policy;

        var outcome = await TestSupport.UploadAsync(harness, "/vol/dir/copy.txt", content);

        outcome.Created.Should().BeTrue();
        outcome.Node.Blob!.Id.Should().Be(existingBlob.Id);
        outcome.Node.Node.IsCanonical.Should().BeFalse();
        policy.Lookups.Should().ContainSingle().Which.Should().Be((existingBlob.Sha256, (long)content.Length));

        partition.UsedBytes.Should().Be(0, "a reference stores no new bytes");
        partition.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        adapter.Objects.Should().NotContainKey("vol/dir/copy.txt");
        adapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));
    }

    /// <summary>Step 9 over an EXISTING node: the overwritten node is TRASHED first (FS §7) — it held its
    /// blob's last live reference, so that blob's object moves into the node's trash slot — and only then is
    /// the new reference created. The response is still a 200.</summary>
    [Fact]
    public async Task Dedup_overwrite_trashes_the_old_node_before_creating_the_new_reference()
    {
        using var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        var adapter = harness.AdapterFor(partition);
        var shared = "content that already exists"u8.ToArray();
        var doomed = "content only b.bin has"u8.ToArray();

        var canonical = await TestSupport.UploadAsync(harness, "/vol/a.bin", shared);
        var replaced = await TestSupport.UploadAsync(harness, "/vol/b.bin", doomed);

        var outcome = await TestSupport.UploadAsync(harness, "/vol/b.bin", shared);

        outcome.Created.Should().BeFalse("an existing live node was replaced");
        outcome.Node.Blob!.Id.Should().Be(canonical.Node.Blob!.Id);
        outcome.Node.Node.IsCanonical.Should().BeFalse();
        outcome.Node.Blob.RefCount.Should().Be(2);

        harness.Index.Blobs.Should().ContainKey(replaced.Node.Blob!.Id, "trashing keeps the reference");
        var trashed = harness.Index.Nodes[replaced.Node.Node.Id];
        trashed.State.Should().Be(NodeState.Trashed);
        trashed.TrashReason.Should().Be(TrashReasons.Overwrite);
        trashed.TrashProviderRef.Should().Be($".psps-trash/{replaced.Node.Node.Id}/b.bin");
        adapter.Objects[$".psps-trash/{replaced.Node.Node.Id}/b.bin"].Should().Equal(doomed);
        adapter.Objects["vol/a.bin"].Should().Equal(shared);
        adapter.Calls.Should().NotContain(c =>
            c.StartsWith("delete ", StringComparison.Ordinal) && !c.Contains(".psps-upload-", StringComparison.Ordinal));
        partition.UsedBytes.Should().Be(shared.Length + doomed.Length);
    }

    [Fact]
    public async Task Dedup_is_skipped_when_the_mode_is_off()
    {
        using var harness = new ServiceTestHarness();
        harness.Settings.Current.Dedup.Mode = "off";
        var partition = harness.AddPartition("p1");
        var content = "shared content"u8.ToArray();

        var policy = new RecordingDedupPolicy(harness, blob: null);
        harness.Dedup = policy;

        var outcome = await TestSupport.UploadAsync(harness, "/vol/dir/copy.txt", content);

        policy.Lookups.Should().BeEmpty();
        outcome.Node.Node.IsCanonical.Should().BeTrue();
        partition.UsedBytes.Should().Be(content.Length);
    }

    [Fact]
    public async Task A_provider_failure_moving_the_temp_object_into_place_is_recorded_against_the_partition()
    {
        var adapter = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "move" ? new StorageAuthException("fake", "token expired") : null,
        };
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake", adapter));
        var partition = harness.AddPartition("p1", adapter);

        var act = () => TestSupport.UploadAsync(harness, "/vol/dir/file.txt", "hello"u8.ToArray());

        await act.Should().ThrowAsync<StorageAuthException>();

        // Carried from the M2 final review: the commit seam's MoveAsync had no partition bookkeeping at all,
        // so a partition whose credentials expired mid-upload kept being chosen.
        partition.HealthOk.Should().BeFalse();
        partition.AuthFailure.Should().BeTrue();
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue();
        enqueued.Should().Be(partition.Id);

        adapter.Objects.Should().BeEmpty("the temp object is cleaned up when the move fails");
        partition.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        partition.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_failed_commit_transaction_releases_the_reservation_and_deletes_the_orphaned_object()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);
        var adapter = harness.AdapterFor(partition);
        var ct = TestContext.Current.CancellationToken;
        var content = "hello"u8.ToArray();
        var path = VirtualPath.Parse("/vol/dir/file.txt");

        var prepared = await harness.Preparer.PrepareAsync(
            new PrepareRequest(path, content.Length, null, ReservationService.OwnerKindRequest, null),
            ct);
        var putResult = await prepared.Adapter.PutAsync(prepared.TempPath, new MemoryStream(content), content.Length, new PutOptions(), ct);

        // Skip the committer's own EnsureFolderAsync transaction so the failure lands on the commit itself.
        harness.Index.ThrowOnNextTransaction = new InvalidOperationException("index is busy");
        harness.Index.TransactionsToSkipBeforeThrow = 1;

        var act = () => harness.Committer.CommitAsync(
            new CommitInput(
                path,
                prepared.Partition,
                prepared.Adapter,
                prepared.TempPath,
                putResult,
                Convert.ToHexStringLower(SHA256.HashData(content)),
                Convert.ToHexStringLower(MD5.HashData(content)),
                content.Length,
                "\"etag\"",
                null,
                null,
                null,
                prepared.Reservation,
                FailIfExists: false),
            ct);

        await act.Should().ThrowAsync<InvalidOperationException>();

        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(0);
        adapter.Objects.Should().BeEmpty("a brand-new file's moved object has no index row, so it is a safe-to-delete orphan");
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path == "/vol/dir/file.txt");
    }

    private sealed class RecordingDedupPolicy(ServiceTestHarness harness, Blob? blob) : IDedupPolicy
    {
        public List<(string Sha256, long Size)> Lookups { get; } = [];

        public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct)
        {
            Lookups.Add((sha256, size));
            return Task.FromResult(blob is not null && blob.Size == size ? blob : null);
        }

        public async Task<Node> AddReferenceAsync(Blob reused, VirtualPath path, NodeMeta meta, CancellationToken ct)
        {
            var parent = await harness.Namespace.EnsureFolderAsync(path.Parent, ct);
            var node = new Node
            {
                Id = Id.New(Id.Node),
                ParentId = parent.Id,
                Name = path.Name,
                Kind = NodeKind.File,
                Path = path.Value,
                State = NodeState.Live,
                Size = reused.Size,
                ContentType = meta.ContentType ?? "application/octet-stream",
                Mtime = meta.Mtime ?? harness.Clock.UtcNow,
                CreatedAt = harness.Clock.UtcNow,
                UpdatedAt = harness.Clock.UtcNow,
                BlobId = reused.Id,
                IsCanonical = false,
            };

            reused.RefCount++;
            return node;
        }
    }
}

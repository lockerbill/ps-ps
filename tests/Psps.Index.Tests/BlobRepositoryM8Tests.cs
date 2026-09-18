using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>The M8 blob queries: cursor-capable streams (so drain, rebalance and scrub can resume from a
/// checkpoint instead of walking from the start), the verify-status listing behind
/// <c>GET /v1/integrity/issues</c>, and the rescan's "everything I did not see is missing" sweep.</summary>
public sealed class BlobRepositoryM8Tests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 3, 0, 0, TimeSpan.Zero);

    /// <summary>Ids are ordinal-sorted keys here, so the fixtures use a fixed, readable ordering rather than
    /// ULIDs — the streams' whole contract is "in id order, strictly after the cursor".</summary>
    private static Blob NewBlob(string id, string partitionId, string holderNodeId, long size = 10) => new()
    {
        Id = id,
        Sha256 = new string('a', 64),
        Md5 = new string('0', 32),
        Size = size,
        ETag = "\"etag\"",
        PartitionId = partitionId,
        ProviderRef = "{}",
        HolderNodeId = holderNodeId,
        CreatedAt = Now,
    };

    private static Partition NewPartition(string name) => new()
    {
        Id = Id.New(Id.Partition),
        Name = name,
        Provider = "localfs",
        State = PartitionState.Active,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static Node NewFileNode(string id, string path) => new()
    {
        Id = id,
        ParentId = null,
        Name = path.TrimStart('/'),
        Kind = NodeKind.File,
        Path = path,
        State = NodeState.Live,
        IsCanonical = true,
        Mtime = Now,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    [Fact]
    public async Task StreamByPartitionAsync_with_a_cursor_resumes_strictly_after_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var partition = NewPartition("stream-cursor");
        await partitions.AddAsync(partition, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/stream-cursor/f.bin");
        await nodes.AddAsync(holder, ct);

        var ids = new[] { "b_sc_1", "b_sc_2", "b_sc_3", "b_sc_4" };
        foreach (var id in ids)
        {
            await blobs.AddAsync(NewBlob(id, partition.Id, holder.Id), ct);
        }

        var all = await CollectAsync(blobs.StreamByPartitionAsync(partition.Id, null, ct));
        var tail = await CollectAsync(blobs.StreamByPartitionAsync(partition.Id, "b_sc_2", ct));

        all.Should().Equal(ids);
        tail.Should().Equal("b_sc_3", "b_sc_4");
        tail.Should().Equal(all.SkipWhile(id => string.CompareOrdinal(id, "b_sc_2") <= 0));
    }

    [Fact]
    public async Task StreamAllAsync_spans_partitions_in_id_order()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var left = NewPartition("stream-all-left");
        var right = NewPartition("stream-all-right");
        await partitions.AddAsync(left, ct);
        await partitions.AddAsync(right, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/stream-all/f.bin");
        await nodes.AddAsync(holder, ct);

        await blobs.AddAsync(NewBlob("b_sa_1", left.Id, holder.Id), ct);
        await blobs.AddAsync(NewBlob("b_sa_2", right.Id, holder.Id), ct);
        await blobs.AddAsync(NewBlob("b_sa_3", left.Id, holder.Id), ct);

        var mine = (await CollectAsync(blobs.StreamAllAsync(null, ct))).Where(id => id.StartsWith("b_sa_", StringComparison.Ordinal));
        var afterFirst = (await CollectAsync(blobs.StreamAllAsync("b_sa_1", ct))).Where(id => id.StartsWith("b_sa_", StringComparison.Ordinal));

        mine.Should().Equal("b_sa_1", "b_sa_2", "b_sa_3");
        afterFirst.Should().Equal("b_sa_2", "b_sa_3");
    }

    [Fact]
    public async Task ListByVerifyStatusAsync_pages_by_id_and_excludes_the_statuses_not_asked_for()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var partition = NewPartition("verify-list");
        await partitions.AddAsync(partition, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/verify-list/f.bin");
        await nodes.AddAsync(holder, ct);

        await AddWithStatusAsync(blobs, NewBlob("b_vl_1", partition.Id, holder.Id), VerifyStatus.Missing, ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vl_2", partition.Id, holder.Id), VerifyStatus.Ok, ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vl_3", partition.Id, holder.Id), VerifyStatus.HashMismatch, ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vl_4", partition.Id, holder.Id), VerifyStatus.Missing, ct);

        var wanted = new[] { VerifyStatus.Missing, VerifyStatus.HashMismatch };

        var first = await blobs.ListByVerifyStatusAsync(wanted, partition.Id, null, 2, ct);
        first.Items.Select(b => b.Id).Should().Equal("b_vl_1", "b_vl_3");
        first.NextCursor.Should().NotBeNull();

        var second = await blobs.ListByVerifyStatusAsync(wanted, partition.Id, first.NextCursor, 2, ct);
        second.Items.Select(b => b.Id).Should().Equal("b_vl_4");
        second.NextCursor.Should().BeNull("a short page is the last one");
    }

    [Fact]
    public async Task ListByVerifyStatusAsync_without_a_partition_spans_partitions()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var left = NewPartition("verify-span-left");
        var right = NewPartition("verify-span-right");
        await partitions.AddAsync(left, ct);
        await partitions.AddAsync(right, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/verify-span/f.bin");
        await nodes.AddAsync(holder, ct);

        await AddWithStatusAsync(blobs, NewBlob("b_vs_1", left.Id, holder.Id), VerifyStatus.Unverifiable, ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vs_2", right.Id, holder.Id), VerifyStatus.Unverifiable, ct);

        var page = await blobs.ListByVerifyStatusAsync([VerifyStatus.Unverifiable], null, null, 100, ct);

        page.Items.Select(b => b.Id).Should().Contain(["b_vs_1", "b_vs_2"]);
    }

    [Fact]
    public async Task CountByVerifyStatusAsync_reports_every_status_including_the_absent_ones()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var partition = NewPartition("verify-counts");
        await partitions.AddAsync(partition, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/verify-counts/f.bin");
        await nodes.AddAsync(holder, ct);

        var before = await blobs.CountByVerifyStatusAsync(ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vc_1", partition.Id, holder.Id), VerifyStatus.SizeMismatch, ct);
        await AddWithStatusAsync(blobs, NewBlob("b_vc_2", partition.Id, holder.Id), VerifyStatus.SizeMismatch, ct);

        var counts = await blobs.CountByVerifyStatusAsync(ct);

        counts.Keys.Should().BeEquivalentTo(Enum.GetValues<VerifyStatus>(), "a status nobody has still reports zero");
        counts[VerifyStatus.SizeMismatch].Should().Be(before[VerifyStatus.SizeMismatch] + 2);
    }

    [Fact]
    public async Task SumSizeByPartitionAsync_equals_the_sum_of_the_partitions_blobs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var mine = NewPartition("sum-size-mine");
        var other = NewPartition("sum-size-other");
        await partitions.AddAsync(mine, ct);
        await partitions.AddAsync(other, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/sum-size/f.bin");
        await nodes.AddAsync(holder, ct);

        await blobs.AddAsync(NewBlob("b_ss_1", mine.Id, holder.Id, size: 100), ct);
        await blobs.AddAsync(NewBlob("b_ss_2", mine.Id, holder.Id, size: 250), ct);
        await blobs.AddAsync(NewBlob("b_ss_3", other.Id, holder.Id, size: 999), ct);

        (await blobs.SumSizeByPartitionAsync(mine.Id, ct)).Should().Be(350);
        (await blobs.SumSizeByPartitionAsync(other.Id, ct)).Should().Be(999);
    }

    [Fact]
    public async Task SumSizeByPartitionAsync_is_zero_for_a_partition_with_no_blobs()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (_, partitions, blobs) = Repositories(scope);

        var empty = NewPartition("sum-size-empty");
        await partitions.AddAsync(empty, ct);

        (await blobs.SumSizeByPartitionAsync(empty.Id, ct)).Should().Be(0);
    }

    [Fact]
    public async Task MarkUnseenMissingAsync_flags_only_the_partitions_blobs_the_rescan_did_not_see()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var mine = NewPartition("mark-unseen-mine");
        var other = NewPartition("mark-unseen-other");
        await partitions.AddAsync(mine, ct);
        await partitions.AddAsync(other, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/mark-unseen/f.bin");
        await nodes.AddAsync(holder, ct);

        var seen = NewBlob("b_mu_seen", mine.Id, holder.Id);
        seen.CreatedAt = Now.AddHours(-1);
        seen.LastVerifiedAt = Now.AddMinutes(1);
        var stale = NewBlob("b_mu_stale", mine.Id, holder.Id);
        stale.CreatedAt = Now.AddHours(-1);
        stale.LastVerifiedAt = Now.AddMinutes(-1);
        var never = NewBlob("b_mu_never", mine.Id, holder.Id);
        never.CreatedAt = Now.AddHours(-1);

        // Committed by an upload that ran alongside the rescan: the walk's listing was taken before it
        // existed, so it was never going to be seen — and it is not missing.
        var fresh = NewBlob("b_mu_fresh", mine.Id, holder.Id);
        fresh.CreatedAt = Now.AddMinutes(1);

        var elsewhere = NewBlob("b_mu_elsewhere", other.Id, holder.Id);
        elsewhere.CreatedAt = Now.AddHours(-1);

        foreach (var blob in new[] { seen, stale, never, fresh, elsewhere })
        {
            await blobs.AddAsync(blob, ct);
        }

        var flagged = await blobs.MarkUnseenMissingAsync(mine.Id, Now, ct);

        flagged.Should().Be(2, "the stale one and the never-verified one");
        (await blobs.GetByIdAsync(stale.Id, ct))!.VerifyStatus.Should().Be(VerifyStatus.Missing);
        (await blobs.GetByIdAsync(stale.Id, ct))!.VerifyDetail.Should().Be("not found by rescan");
        (await blobs.GetByIdAsync(never.Id, ct))!.VerifyStatus.Should().Be(VerifyStatus.Missing);
        (await blobs.GetByIdAsync(seen.Id, ct))!.VerifyStatus.Should().Be(VerifyStatus.Ok);
        (await blobs.GetByIdAsync(fresh.Id, ct))!.VerifyStatus.Should().Be(
            VerifyStatus.Ok, "a blob created after the cutoff was never in the walk's reach");
        (await blobs.GetByIdAsync(elsewhere.Id, ct))!.VerifyStatus.Should().Be(VerifyStatus.Ok);
    }

    /// <summary>The verdict write every scrub, rescan and migration mark goes through: it lands only while
    /// the row is still the blob that was verified. One narrow UPDATE with the identity in its WHERE clause,
    /// so a verdict decided minutes ago can never stamp the caller's snapshot of `partition_id`,
    /// `holder_node_id` and `provider_ref` back over an overwrite or a migration that committed since.</summary>
    [Theory]
    [InlineData("partition")]
    [InlineData("holder")]
    [InlineData("ref")]
    [InlineData(null)]
    public async Task TryStampVerdictAsync_writes_only_while_the_identity_is_unchanged(string? changed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var mine = NewPartition($"verdict-{changed ?? "unchanged"}");
        var other = NewPartition($"verdict-other-{changed ?? "unchanged"}");
        await partitions.AddAsync(mine, ct);
        await partitions.AddAsync(other, ct);

        var holder = NewFileNode(Id.New(Id.Node), $"/verdict/{changed ?? "unchanged"}.bin");
        var otherHolder = NewFileNode(Id.New(Id.Node), $"/verdict/{changed ?? "unchanged"}-2.bin");
        await nodes.AddAsync(holder, ct);
        await nodes.AddAsync(otherHolder, ct);

        var blob = NewBlob(Id.New(Id.Blob), mine.Id, holder.Id);
        blob.ProviderRef = "verdict/a.bin";
        await blobs.AddAsync(blob, ct);

        // What the caller verified, read before the (possible) move.
        var verified = new BlobVerdict(
            blob.Id, mine.Id, holder.Id, "verdict/a.bin", VerifyStatus.Missing, "object not found", Now);

        if (changed is not null)
        {
            var moved = (await blobs.GetByIdAsync(blob.Id, ct))!;
            moved.PartitionId = changed == "partition" ? other.Id : moved.PartitionId;
            moved.HolderNodeId = changed == "holder" ? otherHolder.Id : moved.HolderNodeId;
            moved.ProviderRef = changed == "ref" ? "verdict/b.bin" : moved.ProviderRef;
            await blobs.UpdateAsync(moved, ct);
        }

        var wrote = await blobs.TryStampVerdictAsync(verified, ct);

        var stored = (await blobs.GetByIdAsync(blob.Id, ct))!;
        if (changed is null)
        {
            wrote.Should().BeTrue();
            stored.VerifyStatus.Should().Be(VerifyStatus.Missing);
            stored.VerifyDetail.Should().Be("object not found");
            stored.LastVerifiedAt.Should().Be(Now);
        }
        else
        {
            wrote.Should().BeFalse($"the blob's {changed} no longer matches what was verified");
            stored.VerifyStatus.Should().Be(VerifyStatus.Ok);
            stored.VerifyDetail.Should().BeNull();
            stored.LastVerifiedAt.Should().BeNull();
        }
    }

    /// <summary>The optional half: a rescan re-points `provider_ref` with the verdict, and a full scrub
    /// records a provider hash the blob never had — but only onto a row that still has none, because a hash
    /// is learned, not corrected.</summary>
    [Fact]
    public async Task TryStampVerdictAsync_can_carry_a_new_provider_ref_and_a_learned_hash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var (nodes, partitions, blobs) = Repositories(scope);

        var partition = NewPartition("verdict-extras");
        await partitions.AddAsync(partition, ct);
        var holder = NewFileNode(Id.New(Id.Node), "/verdict/extras.bin");
        await nodes.AddAsync(holder, ct);

        var blob = NewBlob(Id.New(Id.Blob), partition.Id, holder.Id);
        blob.ProviderRef = "verdict/extras.bin";
        await blobs.AddAsync(blob, ct);

        var wrote = await blobs.TryStampVerdictAsync(
            new BlobVerdict(
                blob.Id,
                partition.Id,
                holder.Id,
                "verdict/extras.bin",
                VerifyStatus.Ok,
                null,
                Now,
                NewProviderRef: "verdict/extras-moved.bin",
                ProviderHash: "abc123",
                ProviderHashKind: "md5"),
            ct);

        wrote.Should().BeTrue();
        var stored = (await blobs.GetByIdAsync(blob.Id, ct))!;
        stored.ProviderRef.Should().Be("verdict/extras-moved.bin");
        stored.ProviderHash.Should().Be("abc123");
        stored.ProviderHashKind.Should().Be("md5");

        // A second pass may not overwrite a hash the blob already carries.
        (await blobs.TryStampVerdictAsync(
            new BlobVerdict(
                blob.Id,
                partition.Id,
                holder.Id,
                "verdict/extras-moved.bin",
                VerifyStatus.Ok,
                null,
                Now,
                ProviderHash: "999999",
                ProviderHashKind: "quickxor"),
            ct)).Should().BeTrue();

        stored = (await blobs.GetByIdAsync(blob.Id, ct))!;
        stored.ProviderHash.Should().Be("abc123");
        stored.ProviderHashKind.Should().Be("md5");
    }

    private static (INodeRepository Nodes, IPartitionRepository Partitions, IBlobRepository Blobs) Repositories(IServiceScope scope) =>
        (scope.ServiceProvider.GetRequiredService<INodeRepository>(),
         scope.ServiceProvider.GetRequiredService<IPartitionRepository>(),
         scope.ServiceProvider.GetRequiredService<IBlobRepository>());

    private static async Task AddWithStatusAsync(IBlobRepository blobs, Blob blob, VerifyStatus status, CancellationToken ct)
    {
        blob.VerifyStatus = status;
        await blobs.AddAsync(blob, ct);
    }

    private static async Task<List<string>> CollectAsync(IAsyncEnumerable<Blob> stream)
    {
        var ids = new List<string>();
        await foreach (var blob in stream)
        {
            ids.Add(blob.Id);
        }

        return ids;
    }
}

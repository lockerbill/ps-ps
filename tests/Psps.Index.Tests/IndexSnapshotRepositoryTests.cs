using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>The M8 <c>index_snapshots</c> table (DS §3.2). The listing is what <c>GET /v1/index/snapshots</c>
/// and the retention sweep both read, so it is newest first; and because a snapshot row only records where a
/// copy of the index was left, removing the partition must take its rows with it rather than refusing the
/// delete.</summary>
public sealed class IndexSnapshotRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 9, 16, 3, 0, 0, TimeSpan.Zero);

    private static Partition NewPartition(string name) => new()
    {
        Id = Id.New(Id.Partition),
        Name = name,
        Provider = "localfs",
        State = PartitionState.Active,
        CreatedAt = Now,
        UpdatedAt = Now,
    };

    private static IndexSnapshot NewSnapshot(string partitionId, string name, DateTimeOffset createdAt) => new()
    {
        Id = Id.New(Id.IndexSnapshot),
        PartitionId = partitionId,
        Name = name,
        ProviderRef = """{"path":".psps-index/""" + name + "\"}",
        Size = 4096,
        CreatedAt = createdAt,
    };

    [Fact]
    public async Task ListAsync_without_a_partition_returns_every_snapshot_newest_first()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IIndexSnapshotRepository>();

        var one = NewPartition("list-all-1");
        var two = NewPartition("list-all-2");
        await partitions.AddAsync(one, ct);
        await partitions.AddAsync(two, ct);

        var oldest = NewSnapshot(one.Id, "psps-index-20260914T030000Z.db.gz", Now.AddDays(-2));
        var middle = NewSnapshot(two.Id, "psps-index-20260915T030000Z.db.gz", Now.AddDays(-1));
        var newest = NewSnapshot(one.Id, "psps-index-20260916T030000Z.db.gz", Now);
        await snapshots.AddAsync(oldest, ct);
        await snapshots.AddAsync(middle, ct);
        await snapshots.AddAsync(newest, ct);

        var all = await snapshots.ListAsync(null, ct);

        all.Select(s => s.Id).Should().ContainInOrder(newest.Id, middle.Id, oldest.Id);
        all.Single(s => s.Id == newest.Id).Name.Should().Be("psps-index-20260916T030000Z.db.gz");
        all.Single(s => s.Id == newest.Id).Size.Should().Be(4096);
        all.Single(s => s.Id == newest.Id).ProviderRef.Should().Be(newest.ProviderRef);
    }

    [Fact]
    public async Task ListAsync_with_a_partition_returns_only_that_partitions_snapshots()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IIndexSnapshotRepository>();

        var mine = NewPartition("list-filter-mine");
        var other = NewPartition("list-filter-other");
        await partitions.AddAsync(mine, ct);
        await partitions.AddAsync(other, ct);

        var first = NewSnapshot(mine.Id, "psps-index-20260910T030000Z.db.gz", Now.AddDays(-6));
        var second = NewSnapshot(mine.Id, "psps-index-20260911T030000Z.db.gz", Now.AddDays(-5));
        await snapshots.AddAsync(first, ct);
        await snapshots.AddAsync(second, ct);
        await snapshots.AddAsync(NewSnapshot(other.Id, "psps-index-20260912T030000Z.db.gz", Now.AddDays(-4)), ct);

        var listed = await snapshots.ListAsync(mine.Id, ct);

        listed.Select(s => s.Id).Should().Equal(second.Id, first.Id);
    }

    [Fact]
    public async Task DeleteAsync_removes_one_row()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IIndexSnapshotRepository>();

        var partition = NewPartition("delete-one");
        await partitions.AddAsync(partition, ct);

        var kept = NewSnapshot(partition.Id, "psps-index-20260901T030000Z.db.gz", Now.AddDays(-15));
        var gone = NewSnapshot(partition.Id, "psps-index-20260902T030000Z.db.gz", Now.AddDays(-14));
        await snapshots.AddAsync(kept, ct);
        await snapshots.AddAsync(gone, ct);

        await snapshots.DeleteAsync(gone.Id, ct);

        (await snapshots.ListAsync(partition.Id, ct)).Select(s => s.Id).Should().Equal(kept.Id);
    }

    [Fact]
    public async Task DeleteByPartitionAsync_removes_every_row_of_that_partition_only()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IIndexSnapshotRepository>();

        var mine = NewPartition("delete-by-partition-mine");
        var other = NewPartition("delete-by-partition-other");
        await partitions.AddAsync(mine, ct);
        await partitions.AddAsync(other, ct);

        await snapshots.AddAsync(NewSnapshot(mine.Id, "psps-index-20260903T030000Z.db.gz", Now.AddDays(-13)), ct);
        await snapshots.AddAsync(NewSnapshot(mine.Id, "psps-index-20260904T030000Z.db.gz", Now.AddDays(-12)), ct);
        var survivor = NewSnapshot(other.Id, "psps-index-20260905T030000Z.db.gz", Now.AddDays(-11));
        await snapshots.AddAsync(survivor, ct);

        await snapshots.DeleteByPartitionAsync(mine.Id, ct);

        (await snapshots.ListAsync(mine.Id, ct)).Should().BeEmpty();
        (await snapshots.ListAsync(other.Id, ct)).Select(s => s.Id).Should().Equal(survivor.Id);
    }

    [Fact]
    public async Task Deleting_the_partition_cascades_to_its_snapshot_rows()
    {
        var ct = TestContext.Current.CancellationToken;
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var snapshots = scope.ServiceProvider.GetRequiredService<IIndexSnapshotRepository>();

        var partition = NewPartition("cascade-on-partition-delete");
        await partitions.AddAsync(partition, ct);
        await snapshots.AddAsync(NewSnapshot(partition.Id, "psps-index-20260906T030000Z.db.gz", Now.AddDays(-10)), ct);

        // A snapshot row must never be what stops an operator removing a partition: the copy it points at is
        // just a backup, not user data.
        await partitions.DeleteAsync(partition.Id, ct);

        (await snapshots.ListAsync(partition.Id, ct)).Should().BeEmpty();
    }
}

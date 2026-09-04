using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class PartitionRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Partition NewPartition(string id, string name) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task AddAsync_then_lookups_by_id_name_and_idOrName_all_find_it()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var name = $"lookup-{id}";
        await repo.AddAsync(NewPartition(id, name), CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None))!.Name.Should().Be(name);
        (await repo.GetByNameAsync(name, CancellationToken.None))!.Id.Should().Be(id);
        (await repo.GetByIdOrNameAsync(id, CancellationToken.None))!.Id.Should().Be(id);
        (await repo.GetByIdOrNameAsync(name, CancellationToken.None))!.Id.Should().Be(id);
    }

    [Fact]
    public async Task GetAllAsync_includes_added_partitions()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        await repo.AddAsync(NewPartition(id, $"all-{id}"), CancellationToken.None);

        var all = await repo.GetAllAsync(CancellationToken.None);

        all.Select(p => p.Id).Should().Contain(id);
    }

    [Fact]
    public async Task AddAsync_duplicate_name_throws_AlreadyExistsException()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var name = $"dup-{Guid.NewGuid():N}";
        await repo.AddAsync(NewPartition(Id.New(Id.Partition), name), CancellationToken.None);

        var act = () => repo.AddAsync(NewPartition(Id.New(Id.Partition), name), CancellationToken.None);

        await act.Should().ThrowAsync<AlreadyExistsException>();
    }

    [Fact]
    public async Task AdjustUsedBytesAsync_applies_the_delta_in_a_single_update()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"adjust-{id}");
        partition.UsedBytes = 100;
        await repo.AddAsync(partition, CancellationToken.None);

        await repo.AdjustUsedBytesAsync(id, 50, CancellationToken.None);
        await repo.AdjustUsedBytesAsync(id, -20, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.UsedBytes.Should().Be(130);
    }

    [Fact]
    public async Task UpdateAsync_persists_changes()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"update-{id}");
        await repo.AddAsync(partition, CancellationToken.None);

        partition.State = PartitionState.Draining;
        await repo.UpdateAsync(partition, CancellationToken.None);

        var updated = await repo.GetByIdAsync(id, CancellationToken.None);
        updated!.State.Should().Be(PartitionState.Draining);
    }

    [Fact]
    public async Task DeleteAsync_removes_the_partition()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        await repo.AddAsync(NewPartition(id, $"delete-{id}"), CancellationToken.None);

        await repo.DeleteAsync(id, CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task PreviousState_round_trips_through_UpdateAsync()
    {
        using var scope = fixture.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"previous-state-{id}");
        partition.PreviousState = null;
        await repo.AddAsync(partition, CancellationToken.None);

        (await repo.GetByIdAsync(id, CancellationToken.None))!.PreviousState.Should().BeNull();

        partition.State = PartitionState.Unreachable;
        partition.PreviousState = "active";
        await repo.UpdateAsync(partition, CancellationToken.None);

        var unreachable = await repo.GetByIdAsync(id, CancellationToken.None);
        unreachable!.State.Should().Be(PartitionState.Unreachable);
        unreachable.PreviousState.Should().Be("active");

        // Health check recovery: state restored from previous_state, which is then cleared.
        partition.State = PartitionState.Active;
        partition.PreviousState = null;
        await repo.UpdateAsync(partition, CancellationToken.None);

        var recovered = await repo.GetByIdAsync(id, CancellationToken.None);
        recovered!.State.Should().Be(PartitionState.Active);
        recovered.PreviousState.Should().BeNull();
    }

    [Fact]
    public async Task CountBlobsAsync_counts_blobs_referencing_the_partition()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var partitionId = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(partitionId, $"countblobs-{partitionId}"), CancellationToken.None);

        var nodeId = Id.New(Id.Node);
        await nodes.AddAsync(
            new Node
            {
                Id = nodeId,
                Name = "countblobs-file",
                Kind = NodeKind.File,
                Path = "/countblobs-file",
                State = NodeState.Live,
                IsCanonical = true,
                Mtime = DateTimeOffset.UtcNow,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        await blobs.AddAsync(
            new Blob
            {
                Id = Id.New(Id.Blob),
                Sha256 = new string('f', 64),
                Md5 = new string('0', 32),
                Size = 1,
                ETag = "\"etag\"",
                PartitionId = partitionId,
                ProviderRef = "{}",
                HolderNodeId = nodeId,
                CreatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        var count = await partitions.CountBlobsAsync(partitionId, CancellationToken.None);

        count.Should().Be(1);
    }
}

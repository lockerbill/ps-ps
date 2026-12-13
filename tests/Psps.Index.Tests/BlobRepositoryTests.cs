using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class BlobRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Node NewFileNode(string id, string path, bool canonical) =>
        new()
        {
            Id = id,
            ParentId = null,
            Name = path.TrimStart('/'),
            Kind = NodeKind.File,
            Path = path,
            State = NodeState.Live,
            IsCanonical = canonical,
            Mtime = DateTimeOffset.UtcNow,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static Partition NewPartition(string id, string name, PartitionState state) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            State = state,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static Blob NewBlob(string id, string sha256, long size, string partitionId, string holderNodeId) =>
        new()
        {
            Id = id,
            Sha256 = sha256,
            Md5 = new string('0', 32),
            Size = size,
            ETag = "\"etag\"",
            PartitionId = partitionId,
            ProviderRef = "{}",
            HolderNodeId = holderNodeId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task AddAsync_then_GetByIdAsync_returns_the_blob()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var nodeId = Id.New(Id.Node);
        var partitionId = Id.New(Id.Partition);
        await nodes.AddAsync(NewFileNode(nodeId, "/blob-basic", canonical: true), CancellationToken.None);
        await partitions.AddAsync(NewPartition(partitionId, "blob-basic-partition", PartitionState.Active), CancellationToken.None);

        var blobId = Id.New(Id.Blob);
        await blobs.AddAsync(NewBlob(blobId, new string('a', 64), 10, partitionId, nodeId), CancellationToken.None);

        var fetched = await blobs.GetByIdAsync(blobId, CancellationToken.None);

        fetched.Should().NotBeNull();
        fetched!.Size.Should().Be(10);
    }

    [Fact]
    public async Task FindLiveAsync_returns_the_blob_when_holder_is_live_canonical_and_partition_usable()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var nodeId = Id.New(Id.Node);
        var partitionId = Id.New(Id.Partition);
        var sha = new string('b', 64);
        await nodes.AddAsync(NewFileNode(nodeId, "/find-live-ok", canonical: true), CancellationToken.None);
        await partitions.AddAsync(NewPartition(partitionId, "find-live-ok-partition", PartitionState.ReadOnly), CancellationToken.None);
        await blobs.AddAsync(NewBlob(Id.New(Id.Blob), sha, 42, partitionId, nodeId), CancellationToken.None);

        var found = await blobs.FindLiveAsync(sha, 42, CancellationToken.None);

        found.Should().NotBeNull();
    }

    [Fact]
    public async Task FindLiveAsync_returns_null_when_partition_is_disabled()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var nodeId = Id.New(Id.Node);
        var partitionId = Id.New(Id.Partition);
        var sha = new string('c', 64);
        await nodes.AddAsync(NewFileNode(nodeId, "/find-live-disabled", canonical: true), CancellationToken.None);
        await partitions.AddAsync(NewPartition(partitionId, "find-live-disabled-partition", PartitionState.Disabled), CancellationToken.None);
        await blobs.AddAsync(NewBlob(Id.New(Id.Blob), sha, 42, partitionId, nodeId), CancellationToken.None);

        var found = await blobs.FindLiveAsync(sha, 42, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task FindLiveAsync_returns_null_when_holder_node_is_trashed()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var nodeId = Id.New(Id.Node);
        var partitionId = Id.New(Id.Partition);
        var sha = new string('d', 64);
        var node = NewFileNode(nodeId, "/find-live-trashed", canonical: true);
        node.State = NodeState.Trashed;
        await nodes.AddAsync(node, CancellationToken.None);
        await partitions.AddAsync(NewPartition(partitionId, "find-live-trashed-partition", PartitionState.Active), CancellationToken.None);
        await blobs.AddAsync(NewBlob(Id.New(Id.Blob), sha, 42, partitionId, nodeId), CancellationToken.None);

        var found = await blobs.FindLiveAsync(sha, 42, CancellationToken.None);

        found.Should().BeNull();
    }

    [Fact]
    public async Task DeleteAsync_removes_the_blob()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();

        var nodeId = Id.New(Id.Node);
        var partitionId = Id.New(Id.Partition);
        await nodes.AddAsync(NewFileNode(nodeId, "/blob-delete", canonical: true), CancellationToken.None);
        await partitions.AddAsync(NewPartition(partitionId, "blob-delete-partition", PartitionState.Active), CancellationToken.None);
        var blobId = Id.New(Id.Blob);
        await blobs.AddAsync(NewBlob(blobId, new string('e', 64), 1, partitionId, nodeId), CancellationToken.None);

        await blobs.DeleteAsync(blobId, CancellationToken.None);

        (await blobs.GetByIdAsync(blobId, CancellationToken.None)).Should().BeNull();
    }
}

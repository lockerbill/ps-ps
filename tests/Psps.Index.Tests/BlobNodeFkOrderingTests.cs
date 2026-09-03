using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

/// <summary>Proves the FK-safe write order Core's services (UploadService, NamespaceService,
/// PartitionService) must follow is actually legal against the real, non-deferrable RESTRICT foreign keys
/// <c>nodes.blob_id -&gt; blobs.id</c> and <c>blobs.holder_node_id -&gt; nodes.id</c>, with
/// <c>PRAGMA foreign_keys=ON</c> (<see cref="SqlitePragmaInterceptor"/>). <c>Psps.Core.Tests</c>' in-memory
/// fake enforces the same two FKs, but only real SQLite proves the order isn't just an artifact of the
/// fake's leniency.</summary>
public sealed class BlobNodeFkOrderingTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    [Fact]
    public async Task Create_then_delete_sequence_is_FK_legal_against_real_sqlite()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();

        var partitionId = Id.New(Id.Partition);
        await partitions.AddAsync(
            new Partition
            {
                Id = partitionId,
                Name = "fk-ordering-partition",
                Provider = "localfs",
                State = PartitionState.Active,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            },
            CancellationToken.None);

        var nodeId = Id.New(Id.Node);
        var blobId = Id.New(Id.Blob);
        var now = DateTimeOffset.UtcNow;

        // ---- Create sequence: node (BlobId = null) -> blob (HolderNodeId = node id) -> node.BlobId = blob id.
        // Reversing the first two statements (blob first) would violate blobs.holder_node_id -> nodes.id,
        // since no node row would exist yet for the blob to name as its holder.
        var node = new Node
        {
            Id = nodeId,
            ParentId = null,
            Name = "fk-ordering-file",
            Kind = NodeKind.File,
            Path = "/fk-ordering-file",
            State = NodeState.Live,
            Size = 3,
            Mtime = now,
            CreatedAt = now,
            UpdatedAt = now,
            BlobId = null,
            IsCanonical = true,
        };
        await nodes.AddAsync(node, CancellationToken.None);

        var blob = new Blob
        {
            Id = blobId,
            Sha256 = new string('a', 64),
            Md5 = new string('a', 32),
            Size = 3,
            ETag = "\"a\"",
            PartitionId = partitionId,
            ProviderRef = "{}",
            HolderNodeId = nodeId,
            RefCount = 1,
            CreatedAt = now,
        };
        await blobs.AddAsync(blob, CancellationToken.None);

        node.BlobId = blobId;
        await nodes.UpdateAsync(node, CancellationToken.None);

        var afterCreate = await nodes.GetByIdAsync(nodeId, CancellationToken.None);
        afterCreate.Should().NotBeNull();
        afterCreate!.BlobId.Should().Be(blobId);

        // ---- Delete sequence: node.BlobId = null -> delete blob -> delete node.
        // Reversing the last two (deleting the node first) would violate blobs.holder_node_id -> nodes.id,
        // since the blob row would still name the now-gone node as its holder; deleting the blob before
        // nulling node.BlobId would violate nodes.blob_id -> blobs.id the same way.
        node.BlobId = null;
        await nodes.UpdateAsync(node, CancellationToken.None);
        await blobs.DeleteAsync(blobId, CancellationToken.None);
        await nodes.DeleteAsync(nodeId, CancellationToken.None);

        (await nodes.GetByIdAsync(nodeId, CancellationToken.None)).Should().BeNull();
        (await blobs.GetByIdAsync(blobId, CancellationToken.None)).Should().BeNull();
    }
}

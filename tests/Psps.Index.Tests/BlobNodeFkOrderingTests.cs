using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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
    /// <summary>The dedup shape of the same rule (DS §8.3): a blob referenced by a canonical node AND two
    /// reference nodes can only be deleted once EVERY one of them has let go — which is what
    /// <see cref="INodeRepository.ListByBlobAsync"/> exists to find, and what a force-removal of a partition
    /// must do. Nulling only the holder's blob_id, as it used to, leaves the RESTRICT FK holding and the
    /// delete fails.</summary>
    [Fact]
    public async Task Deleting_a_shared_blob_needs_every_referencing_node_to_let_go_first()
    {
        using var scope = fixture.CreateScope();
        var nodes = scope.ServiceProvider.GetRequiredService<INodeRepository>();
        var blobs = scope.ServiceProvider.GetRequiredService<IBlobRepository>();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var ct = CancellationToken.None;
        var now = DateTimeOffset.UtcNow;

        var partitionId = Id.New(Id.Partition);
        await partitions.AddAsync(
            new Partition
            {
                Id = partitionId,
                Name = "shared-blob-partition",
                Provider = "localfs",
                State = PartitionState.Active,
                CreatedAt = now,
                UpdatedAt = now,
            },
            ct);

        var blobId = Id.New(Id.Blob);
        var holderId = Id.New(Id.Node);
        var ids = new List<string>();

        foreach (var (name, isCanonical) in new[] { ("shared-a", true), ("shared-b", false), ("shared-c", false) })
        {
            var id = isCanonical ? holderId : Id.New(Id.Node);
            ids.Add(id);
            await nodes.AddAsync(
                new Node
                {
                    Id = id,
                    ParentId = null,
                    Name = name,
                    Kind = NodeKind.File,
                    Path = $"/{name}",
                    State = NodeState.Live,
                    Size = 3,
                    Mtime = now,
                    CreatedAt = now,
                    UpdatedAt = now,
                    BlobId = null,
                    IsCanonical = isCanonical,
                },
                ct);
        }

        await blobs.AddAsync(
            new Blob
            {
                Id = blobId,
                Sha256 = new string('b', 64),
                Md5 = new string('b', 32),
                Size = 3,
                ETag = "\"b\"",
                PartitionId = partitionId,
                ProviderRef = "{}",
                HolderNodeId = holderId,
                RefCount = 3,
                CreatedAt = now,
            },
            ct);

        foreach (var id in ids)
        {
            var node = (await nodes.GetByIdAsync(id, ct))!;
            node.BlobId = blobId;
            await nodes.UpdateAsync(node, ct);
        }

        (await nodes.ListByBlobAsync(blobId, ct)).Select(n => n.Id).Should().BeEquivalentTo(ids);

        // From here on, a FRESH scope per step: with the nodes tracked by the scope above, EF Core's own
        // fixup would quietly null their blob_id for us and hide the constraint. A request that only loaded
        // the holder — which is exactly what PartitionService.RemoveAsync used to do — has the references
        // untracked, and then the database itself is what says no.
        using (var holderOnlyScope = fixture.CreateScope())
        {
            var scopedNodes = holderOnlyScope.ServiceProvider.GetRequiredService<INodeRepository>();
            var scopedBlobs = holderOnlyScope.ServiceProvider.GetRequiredService<IBlobRepository>();

            // Only the holder is loaded and cleared, exactly as PartitionService.RemoveAsync used to do.
            var holder = (await scopedNodes.GetByIdAsync(holderId, ct))!;
            holder.BlobId = null;
            holder.State = NodeState.Missing;
            holder.IsCanonical = false;
            await scopedNodes.UpdateAsync(holder, ct);

            var premature = () => scopedBlobs.DeleteAsync(blobId, ct);
            await premature.Should().ThrowAsync<DbUpdateException>("the two reference rows still hold nodes.blob_id -> blobs.id");
        }

        // Every reference lets go — then the row goes.
        using (var allReferencesScope = fixture.CreateScope())
        {
            var scopedNodes = allReferencesScope.ServiceProvider.GetRequiredService<INodeRepository>();
            var scopedBlobs = allReferencesScope.ServiceProvider.GetRequiredService<IBlobRepository>();

            foreach (var node in await scopedNodes.ListByBlobAsync(blobId, ct))
            {
                node.BlobId = null;
                node.State = NodeState.Missing;
                node.IsCanonical = false;
                await scopedNodes.UpdateAsync(node, ct);
            }

            await scopedBlobs.DeleteAsync(blobId, ct);
        }

        using var verifyScope = fixture.CreateScope();
        var finalNodes = verifyScope.ServiceProvider.GetRequiredService<INodeRepository>();
        (await verifyScope.ServiceProvider.GetRequiredService<IBlobRepository>().GetByIdAsync(blobId, ct)).Should().BeNull();

        foreach (var id in ids)
        {
            var node = (await finalNodes.GetByIdAsync(id, ct))!;
            node.BlobId.Should().BeNull();
            node.State.Should().Be(NodeState.Missing);
            node.IsCanonical.Should().BeFalse();
        }
    }
}

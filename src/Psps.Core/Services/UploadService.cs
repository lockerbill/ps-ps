using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Streams;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Single-shot upload pipeline (DS §6.1). Resumable/multipart uploads and same-content dedup
/// arrive in M3; this M1 implementation always writes to a temp object then moves it into place.</summary>
public sealed class UploadService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IUnitOfWork uow,
    IClock clock,
    NamespaceService namespaceService,
    SimplePlacement placement)
{
    public async Task<PutOutcome> PutAsync(PutRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path;
        if (path.IsRoot || path.IsVolume)
        {
            throw new InvalidPathException("FileAtRoot", "Files need a parent folder (depth >= 2).");
        }

        var parentPath = path.Parent;
        var parentNode = await namespaceService.EnsureFolderAsync(parentPath, ct).ConfigureAwait(false);

        var existing = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            if (request.FailIfExists)
            {
                throw new PreconditionFailedException($"'{path}' already exists.");
            }

            if (existing.Kind == NodeKind.Folder)
            {
                throw new ConflictException($"'{path}' is a folder.");
            }
        }

        var partition = await placement.ChooseAsync(request.Length, request.PartitionOverride, ct).ConfigureAwait(false);
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        var parentProviderPath = parentPath.ToProviderPath();
        await adapter.EnsureFolderAsync(parentProviderPath, ct).ConfigureAwait(false);

        var tempPath = parentProviderPath.Combine($".psps-upload-{Ulid.NewString()}-{path.Name}");
        var options = new PutOptions(request.ContentType, request.Mtime);

        // Order matters: hashing sits inside length-enforcement, so the recorded hash covers exactly the
        // bytes accepted (never bytes beyond a declared-but-wrong Content-Length).
        await using var hashing = new HashingStream(request.Content);
        await using var lengthEnforced = new LengthEnforcingStream(hashing, request.Length);

        PutResult putResult;
        try
        {
            putResult = await adapter.PutAsync(tempPath, lengthEnforced, request.Length, options, ct).ConfigureAwait(false);
        }
        catch (LengthMismatchException)
        {
            await DeleteTempBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ValidationException("Request body length does not match Content-Length.");
        }
        catch
        {
            await DeleteTempBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw;
        }

        if (request.ExpectedSha256 is not null &&
            !string.Equals(request.ExpectedSha256, hashing.Sha256Hex, StringComparison.OrdinalIgnoreCase))
        {
            await DeleteTempBestEffortAsync(adapter, tempPath).ConfigureAwait(false);
            throw new ChecksumMismatchException(
                $"Expected SHA-256 '{request.ExpectedSha256}' but the uploaded content hashed to '{hashing.Sha256Hex}'.");
        }

        Blob? oldBlob = null;
        Partition? oldPartition = null;
        if (existing?.BlobId is not null)
        {
            oldBlob = await blobs.GetByIdAsync(existing.BlobId, ct).ConfigureAwait(false);
            if (oldBlob is not null)
            {
                oldPartition = await partitions.GetByIdAsync(oldBlob.PartitionId, ct).ConfigureAwait(false);
                if (oldPartition is not null)
                {
                    var oldAdapter = await adapters.GetAsync(oldPartition, ct).ConfigureAwait(false);

                    // M1 interim (no trash until M6): overwrite deletes the old object permanently.
                    await oldAdapter.DeleteAsync(new ProviderRef(oldBlob.ProviderRef), ct).ConfigureAwait(false);
                }
            }
        }

        var movedRef = await adapter.MoveAsync(putResult.Ref, path.ToProviderPath(), ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        var nodeId = existing?.Id ?? Id.New(Id.Node);
        var newBlob = new Blob
        {
            Id = Id.New(Id.Blob),
            Sha256 = hashing.Sha256Hex,
            Md5 = hashing.Md5Hex,
            Size = putResult.Size,
            ETag = $"\"{hashing.Md5Hex}\"",
            ProviderHashKind = putResult.Md5 is not null ? "md5" : null,
            ProviderHash = putResult.ProviderHash,
            PartitionId = partition.Id,
            ProviderRef = movedRef.Json,
            HolderNodeId = nodeId,
            RefCount = 1,
            CreatedAt = now,
        };

        Node? createdNode = null;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await blobs.AddAsync(newBlob, innerCt).ConfigureAwait(false);

                if (existing is not null)
                {
                    existing.Size = putResult.Size;
                    existing.ContentType = request.ContentType ?? "application/octet-stream";
                    existing.Mtime = request.Mtime ?? now;
                    existing.BlobId = newBlob.Id;
                    existing.IsCanonical = true;
                    existing.UpdatedAt = now;
                    await nodes.UpdateAsync(existing, innerCt).ConfigureAwait(false);
                }
                else
                {
                    createdNode = new Node
                    {
                        Id = nodeId,
                        ParentId = parentNode.Id,
                        Name = path.Name,
                        Kind = NodeKind.File,
                        Path = path.Value,
                        State = NodeState.Live,
                        Size = putResult.Size,
                        ContentType = request.ContentType ?? "application/octet-stream",
                        Mtime = request.Mtime ?? now,
                        CreatedAt = now,
                        UpdatedAt = now,
                        BlobId = newBlob.Id,
                        IsCanonical = true,
                    };
                    await nodes.AddAsync(createdNode, innerCt).ConfigureAwait(false);
                }

                if (oldBlob is not null)
                {
                    await blobs.DeleteAsync(oldBlob.Id, innerCt).ConfigureAwait(false);
                    if (oldPartition is not null)
                    {
                        await partitions.AdjustUsedBytesAsync(oldPartition.Id, -oldBlob.Size, innerCt).ConfigureAwait(false);
                    }
                }

                await partitions.AdjustUsedBytesAsync(partition.Id, putResult.Size, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        var finalNode = existing ?? createdNode!;
        var nodeInfo = new NodeInfo(finalNode, newBlob, partition);
        return new PutOutcome(nodeInfo, Created: existing is null);
    }

    /// <summary>Best-effort cleanup of the temp object after a failed upload; never throws. The temp path
    /// might not have an object yet (failure before the provider created anything), so this stats first.</summary>
    private static async Task DeleteTempBestEffortAsync(IStorageAdapter adapter, ProviderPath tempPath)
    {
        try
        {
            var info = await adapter.StatAsync(tempPath, CancellationToken.None).ConfigureAwait(false);
            if (info is not null)
            {
                await adapter.DeleteAsync(info.Ref, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best effort: upload-cleanup (M3) sweeps anything left behind.
        }
    }
}

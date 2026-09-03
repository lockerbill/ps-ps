using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Services;

public sealed class DownloadService(INodeRepository nodes, IBlobRepository blobs, IPartitionRepository partitions, IAdapterRegistry adapters)
{
    public async Task<DownloadResult> OpenAsync(VirtualPath path, ByteRange? range, CancellationToken ct)
    {
        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        if (node.Kind != NodeKind.File)
        {
            throw new ConflictException($"'{path}' is a folder.");
        }

        if (node.BlobId is null)
        {
            throw new BlobNotFoundException($"'{path}' has no content.");
        }

        var blob = await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{node.BlobId}' not found.");

        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        if (partition.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new PartitionUnavailableException(partition.Name, $"Partition '{partition.Name}' is {partition.State}.");
        }

        var size = blob.Size;
        long start = 0;
        var end = size - 1;
        var isPartial = false;
        ByteRange? adapterRange = null;

        if (range is not null)
        {
            start = range.Value.Start;
            end = range.Value.End ?? size - 1;

            if (start < 0 || start >= size || end < start)
            {
                // Details["size"] lets the HTTP layer set Content-Range: bytes */<size> on the 416 response
                // (RFC 7233 §4.4) without having to re-derive the blob's size itself.
                throw new RangeNotSatisfiableException($"Range not satisfiable for '{path}' (size {size}).")
                {
                    Details = new Dictionary<string, object?> { ["size"] = size },
                };
            }

            if (end > size - 1)
            {
                end = size - 1;
            }

            isPartial = true;
            adapterRange = new ByteRange(start, end);
        }

        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
        var stream = await adapter.OpenReadAsync(new ProviderRef(blob.ProviderRef), adapterRange, ct).ConfigureAwait(false);

        var nodeInfo = new NodeInfo(node, blob, partition);
        var length = size == 0 ? 0 : end - start + 1;
        return new DownloadResult(nodeInfo, stream, start, length, size, isPartial);
    }
}

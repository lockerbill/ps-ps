using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Streams;
using Psps.Core.Time;

namespace Psps.Core.Services;

public sealed class DownloadService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IClock clock,
    ILogger<DownloadService> log)
{
    public async Task<DownloadResult> OpenAsync(VirtualPath path, ByteRange? range, CancellationToken ct)
    {
        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        if (node.Kind != NodeKind.File)
        {
            throw new ConflictException($"'{path}' is a folder.");
        }

        var info = await ResolveContentAsync(node, blobs, partitions, ct).ConfigureAwait(false);
        return await OpenResolvedAsync(info, range, ct).ConfigureAwait(false);
    }

    /// <summary>The one definition of "what it takes to read this node's bytes": its blob, that blob's
    /// partition, and the partition being in a state that can serve. <see cref="ShareService"/> uses this
    /// too, so the anonymous <c>/s/{token}</c> route cannot drift from the authenticated one when the rule
    /// changes.</summary>
    internal static async Task<NodeInfo> ResolveContentAsync(
        Node node,
        IBlobRepository blobs,
        IPartitionRepository partitions,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.BlobId is null)
        {
            throw new BlobNotFoundException($"'{node.Path}' has no content.");
        }

        var blob = await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{node.BlobId}' not found.");

        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        EnsureReadable(partition);
        return new NodeInfo(node, blob, partition);
    }

    /// <summary>FS §4.2: a partition an operator has disabled, or one the health check cannot reach, serves
    /// nothing — 503, not a failed read halfway through a body.</summary>
    internal static void EnsureReadable(Partition partition)
    {
        ArgumentNullException.ThrowIfNull(partition);

        if (partition.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new PartitionUnavailableException(partition.Name, $"Partition '{partition.Name}' is {partition.State}.");
        }
    }

    /// <summary>The same download from a node that has ALREADY been resolved: what the share route hands over
    /// (<c>ShareAccess.Info</c>) and what S3 <c>UploadPartCopy</c> stat'ed before it waited for its upload's
    /// lock.
    ///
    /// <para>The caller's <see cref="NodeInfo"/> is a snapshot, so it is not trusted (ADR-0034). The node is
    /// re-read by id, and then its blob: the node must still be live and still reference the snapshot's
    /// blob, or the answer is <see cref="NotFoundException"/> and nothing is read from any provider. A node
    /// that has gone to the trash, been purged or been overwritten since the snapshot was taken therefore
    /// never streams. The bytes are opened with the RE-READ blob's <c>ProviderRef</c> on that blob's
    /// partition, itself re-read and checked for a state that can serve, so a blob migrated in between is
    /// read where it now lives and a partition disabled in between serves nothing. Whatever the caller checked
    /// against the snapshot — conditions, a range, the size — still holds, because it is the same blob.</para></summary>
    public async Task<DownloadResult> OpenAsync(NodeInfo info, ByteRange? range, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(info);

        var snapshot = info.Node;
        var path = snapshot.Path;

        if (snapshot.Kind != NodeKind.File)
        {
            throw new ConflictException($"'{path}' is a folder.");
        }

        var snapshotBlob = info.Blob ?? throw new BlobNotFoundException($"'{path}' has no content.");

        var node = await nodes.GetByIdAsync(snapshot.Id, ct).ConfigureAwait(false);
        if (node is null ||
            node.State != NodeState.Live ||
            !string.Equals(node.BlobId, snapshotBlob.Id, StringComparison.Ordinal))
        {
            throw new NotFoundException($"'{path}' does not exist.");
        }

        var blob = await blobs.GetByIdAsync(snapshotBlob.Id, ct).ConfigureAwait(false)
            ?? throw new BlobNotFoundException($"Blob '{snapshotBlob.Id}' not found.");

        // Never the snapshot's partition row: its state may be as old as the snapshot (a partition disabled or
        // unreachable since serves nothing, FS §4.2), and the adapter cache is keyed by the row's updated_at,
        // so a stale row would build an adapter from a config a PATCH or reauth has since replaced.
        var partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{blob.PartitionId}' not found.");

        EnsureReadable(partition);
        return await OpenResolvedAsync(new NodeInfo(node, blob, partition), range, ct).ConfigureAwait(false);
    }

    /// <summary>Opens a node this request has just resolved itself; the caller has already applied
    /// <see cref="ResolveContentAsync"/>'s checks.</summary>
    private async Task<DownloadResult> OpenResolvedAsync(NodeInfo info, ByteRange? range, CancellationToken ct)
    {
        var path = info.Node.Path;
        var blob = info.Blob!;
        var partition = info.Partition!;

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

        var length = size == 0 ? 0 : end - start + 1;

        // The provider's stream is held to the length the index says the blob has. Ending early means the
        // object no longer matches the index, which is exactly what verify_status records — the flagging
        // lives here, in Core, so every caller (REST now, S3 later) gets it, not just one endpoint.
        var checkedStream = new LengthCheckedReadStream(
            stream,
            length,
            // CancellationToken.None deliberately: the request's own token is usually already cancelled by
            // the time a broken download unwinds, and the flag has to survive that.
            (copied, _) => FlagSizeMismatchAsync(blob, copied, length, CancellationToken.None));

        return new DownloadResult(info, checkedStream, start, length, size, isPartial);
    }

    /// <summary>Records that the provider returned fewer bytes than the index expects (FS §10
    /// <c>size-mismatch</c>). Best effort: the download is already failing, and losing the flag must not
    /// replace that failure with a bookkeeping one.</summary>
    private async Task FlagSizeMismatchAsync(Blob blob, long copied, long expected, CancellationToken ct)
    {
        try
        {
            blob.VerifyStatus = VerifyStatus.SizeMismatch;
            blob.VerifyDetail = $"download returned {copied} of {expected} bytes";
            blob.LastVerifiedAt = clock.UtcNow;
            await blobs.UpdateAsync(blob, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Failed to flag blob {BlobId} as size-mismatch after a short provider read", blob.Id);
        }
    }
}

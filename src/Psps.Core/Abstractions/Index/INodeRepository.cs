using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Abstractions.Index;

/// <summary>Every write method persists immediately (SaveChangesAsync); <see cref="IUnitOfWork"/> only groups them.</summary>
public interface INodeRepository
{
    Task<Node?> GetByIdAsync(string id, CancellationToken ct);

    /// <summary>Every node matching one of <paramref name="ids"/>, whatever its state, in one query — the
    /// batch a caller with a page of foreign keys (e.g. <c>ShareService.ListAsync</c>'s <c>node_id</c>s) uses
    /// instead of one <see cref="GetByIdAsync"/> per row. An id with no matching node is simply absent from
    /// the result, not an error.</summary>
    Task<IReadOnlyList<Node>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct);

    Task<Node?> GetLiveByPathAsync(VirtualPath path, CancellationToken ct);

    Task<IReadOnlyList<Node>> GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct);

    /// <summary>Live only, ORDER BY name (BINARY); parentId null = volumes.</summary>
    Task<Page<Node>> ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct);

    /// <summary>Live only, path-ordered, excludes the root itself.</summary>
    Task<Page<Node>> ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct);

    /// <summary>Live non-volume nodes of <paramref name="kind"/> whose S3 <em>sort key</em> is
    /// &gt;= <paramref name="fromInclusive"/> and &lt; <paramref name="toExclusive"/> (null = unbounded),
    /// ordered by that key (BINARY / byte order), at most <paramref name="limit"/> rows. Backs
    /// <c>ListObjects</c>/<c>ListObjectsV2</c> (DS §4, §10.2).
    ///
    /// The sort key is the node's path for a file and the node's path plus a trailing <c>'/'</c> for a
    /// folder, because S3 lists a folder under the key <c>&lt;relative path&gt;/</c>: <c>/b/2025-x</c> must
    /// list before <c>/b/2025</c> exactly as <c>2025-x/</c> lists before <c>2025/</c> ('-' 0x2D &lt; '/'
    /// 0x2F), which plain path order gets backwards. Volumes are excluded: a bucket is never one of its own
    /// entries.</summary>
    Task<IReadOnlyList<Node>> ListLiveByPathRangeAsync(
        NodeKind kind,
        string fromInclusive,
        string? toExclusive,
        int limit,
        CancellationToken ct);

    Task<int> CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct);

    /// <summary>The total size of the live files under <paramref name="root"/>, in one <c>SUM</c> — the
    /// <c>bytesTotal</c> a folder job reports (FS §16), measured once at enqueue. Counts a reference's size
    /// like any other file's: what the progress bar is about is how much of the SUBTREE the job has got
    /// through, not how many bytes cross a wire.</summary>
    Task<long> SumLiveFileBytesUnderAsync(VirtualPath root, CancellationToken ct);

    /// <summary>The distinct <c>blobs.partition_id</c> of every live file under <paramref name="root"/>, in
    /// one query — what a folder job declares as the partitions it will perform I/O against (DS §8.9). A file
    /// with no blob of its own contributes nothing, because it has no object anywhere.</summary>
    Task<IReadOnlyList<string>> ListPartitionIdsUnderAsync(VirtualPath root, CancellationToken ct);

    Task<bool> HasLiveChildrenAsync(string nodeId, CancellationToken ct);

    /// <summary>Every LIVE node referencing <paramref name="blobId"/>, ordered by path (ordinal/BINARY) —
    /// the deterministic holder order of DS §8.3, so a canonical node's removal always promotes the same
    /// reference.</summary>
    Task<IReadOnlyList<Node>> ListLiveByBlobAsync(string blobId, CancellationToken ct);

    /// <summary>Every node referencing <paramref name="blobId"/> whatever its state (live, trashed or already
    /// missing), ordered by path. Used where a blob row is about to disappear and EVERY referencing node has
    /// to let go of it first — <c>nodes.blob_id -&gt; blobs.id</c> is a non-deferrable RESTRICT FK, so a
    /// reference left behind turns the delete into a constraint violation.</summary>
    Task<IReadOnlyList<Node>> ListByBlobAsync(string blobId, CancellationToken ct);

    /// <summary>Trashed nodes, newest first (<c>trashed_at</c> descending, then <c>id</c> descending), the
    /// order FS §7's listing renders. <paramref name="pathPrefix"/>, when given, matches
    /// <c>trash_original_path</c> — the path the client knew the file by, not the trash slot. The cursor is
    /// base64url of <c>&lt;trashedAtUnixMs&gt;|&lt;id&gt;</c>, so a page stays stable while older entries are
    /// purged underneath it.</summary>
    Task<Page<Node>> ListTrashedAsync(string? cursor, int limit, string? pathPrefix, CancellationToken ct);

    /// <summary>Trashed nodes with <c>trashed_at &lt; cutoff</c>, oldest first, at most
    /// <paramref name="limit"/> rows — one page of the bulk purge (FS §7, DS §8.4).</summary>
    Task<IReadOnlyList<Node>> ListTrashedOlderThanAsync(DateTimeOffset cutoff, int limit, CancellationToken ct);

    /// <summary>The node with this id if it is trashed; null when it is missing or still live.</summary>
    Task<Node?> GetTrashedByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Node node, CancellationToken ct);

    Task UpdateAsync(Node node, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>DS §3.3: UPDATE nodes SET path = new || substr(path, length(old)+1) WHERE path = old OR path LIKE old || '/%'.</summary>
    Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct);

    /// <summary>Path order, batched internally. <paramref name="afterPath"/> (a raw <c>nodes.path</c> value,
    /// null for "from the beginning") resumes the stream strictly after that path — what a checkpointed
    /// folder job picks up from, so a resumed run does not re-read the subtree it has already walked.</summary>
    IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, string? afterPath, CancellationToken ct);
}

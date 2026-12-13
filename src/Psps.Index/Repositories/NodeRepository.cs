using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Index.Repositories;

internal sealed class NodeRepository(PspsDbContext db) : INodeRepository
{
    private const int StreamBatchSize = 500;

    public async Task<Node?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Nodes.AsNoTracking().FirstOrDefaultAsync(n => n.Id == id, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Node>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);

        if (ids.Count == 0)
        {
            return [];
        }

        return await db.Nodes.AsNoTracking().Where(n => ids.Contains(n.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<Node?> GetLiveByPathAsync(VirtualPath path, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .FirstOrDefaultAsync(n => n.State == NodeState.Live && n.Path == path.Value, ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Node>> GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct)
    {
        var values = paths.Select(p => p.Value).ToArray();
        return await db.Nodes.AsNoTracking()
            .Where(n => n.State == NodeState.Live && values.Contains(n.Path))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<Page<Node>> ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct)
    {
        var query = db.Nodes.AsNoTracking().Where(n => n.State == NodeState.Live && n.ParentId == parentId);

        if (cursor is not null)
        {
            var lastName = Base64UrlCursor.Decode(cursor);
            query = query.Where(n => n.Name.CompareTo(lastName) > 0);
        }

        var items = await query.OrderBy(n => n.Name).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var nextCursor = items.Count == limit ? Base64UrlCursor.Encode(items[^1].Name) : null;
        return new Page<Node>(items, nextCursor);
    }

    public async Task<Page<Node>> ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct)
    {
        var query = LiveSubtreeQuery(root);

        if (cursor is not null)
        {
            var lastPath = Base64UrlCursor.Decode(cursor);
            query = query.Where(n => n.Path.CompareTo(lastPath) > 0);
        }

        var items = await query.OrderBy(n => n.Path).Take(limit).ToListAsync(ct).ConfigureAwait(false);
        var nextCursor = items.Count == limit ? Base64UrlCursor.Encode(items[^1].Path) : null;
        return new Page<Node>(items, nextCursor);
    }

    /// <summary>SQLite's TEXT default collation is BINARY, so the half-open <c>path &gt;= @from AND
    /// path &lt; @to</c> comparison below is already the byte order S3 lists in. Folders are compared and
    /// ordered on <c>path || '/'</c> — their S3 marker key — for the reason spelled out on
    /// <see cref="INodeRepository.ListLiveByPathRangeAsync"/>; the redundant plain-<c>path</c> bounds beside
    /// it are implied by the key bounds and exist only so <c>ix_nodes_path</c> stays usable as a range seek
    /// instead of the expression forcing a scan.</summary>
    public async Task<IReadOnlyList<Node>> ListLiveByPathRangeAsync(
        NodeKind kind,
        string fromInclusive,
        string? toExclusive,
        int limit,
        CancellationToken ct)
    {
        var query = db.Nodes.AsNoTracking()
            .Where(n => n.State == NodeState.Live && n.Kind == kind && n.ParentId != null);

        if (kind == NodeKind.Folder)
        {
            var seek = FolderPathSeekBound(fromInclusive);
            query = query.Where(n => n.Path.CompareTo(seek) >= 0 && (n.Path + "/").CompareTo(fromInclusive) >= 0);

            if (toExclusive is not null)
            {
                query = query.Where(n => n.Path.CompareTo(toExclusive) < 0 && (n.Path + "/").CompareTo(toExclusive) < 0);
            }

            return await query.OrderBy(n => n.Path + "/").Take(limit).ToListAsync(ct).ConfigureAwait(false);
        }

        query = query.Where(n => n.Path.CompareTo(fromInclusive) >= 0);

        if (toExclusive is not null)
        {
            query = query.Where(n => n.Path.CompareTo(toExclusive) < 0);
        }

        return await query.OrderBy(n => n.Path).Take(limit).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The lowest <c>path</c> a folder can hold while its marker key (<c>path || '/'</c>) still
    /// sorts at or after <paramref name="fromInclusive"/>. Such a folder either has
    /// <c>path &gt;= fromInclusive</c> outright, or its path is a proper prefix of <paramref name="fromInclusive"/>
    /// cut immediately before a character below <c>'/'</c> (0x2F) — or, when there is no such character, cut
    /// before a trailing <c>'/'</c>. Taking the first such cut therefore bounds every match from below.</summary>
    private static string FolderPathSeekBound(string fromInclusive)
    {
        for (var i = 0; i < fromInclusive.Length; i++)
        {
            if (fromInclusive[i] < '/')
            {
                return fromInclusive[..i];
            }
        }

        return fromInclusive.EndsWith('/') ? fromInclusive[..^1] : fromInclusive;
    }

    public async Task<int> CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct) =>
        await LiveSubtreeQuery(root).CountAsync(n => n.Kind == NodeKind.File, ct).ConfigureAwait(false);

    public async Task<long> SumLiveFileBytesUnderAsync(VirtualPath root, CancellationToken ct) =>
        await LiveSubtreeQuery(root)
            .Where(n => n.Kind == NodeKind.File)
            .SumAsync(n => n.Size, ct)
            .ConfigureAwait(false);

    /// <summary>One join, not a walk: the subtree's live files are matched against <c>blobs</c> and only the
    /// distinct partition ids come back, so enqueueing a folder job over a 5 000-file subtree costs one query
    /// rather than one blob lookup per file.</summary>
    public async Task<IReadOnlyList<string>> ListPartitionIdsUnderAsync(VirtualPath root, CancellationToken ct) =>
        await LiveSubtreeQuery(root)
            .Where(n => n.Kind == NodeKind.File && n.BlobId != null)
            .Join(db.Blobs.AsNoTracking(), n => n.BlobId, b => b.Id, (n, b) => b.PartitionId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task<bool> HasLiveChildrenAsync(string nodeId, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .AnyAsync(n => n.State == NodeState.Live && n.ParentId == nodeId, ct)
            .ConfigureAwait(false);

    /// <summary>SQLite's default TEXT collation is BINARY, so <c>ORDER BY path</c> is already the ordinal
    /// order DS §8.3 requires for deterministic holder selection.</summary>
    public async Task<IReadOnlyList<Node>> ListLiveByBlobAsync(string blobId, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .Where(n => n.State == NodeState.Live && n.BlobId == blobId)
            .OrderBy(n => n.Path)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task<IReadOnlyList<Node>> ListByBlobAsync(string blobId, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .Where(n => n.BlobId == blobId)
            .OrderBy(n => n.Path)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Backed by <c>ix_nodes_state_trashed_at</c>. The keyset cursor compares the pair
    /// <c>(trashed_at, id)</c> the same way the ORDER BY does, so purges and new trash entries arriving
    /// between pages neither duplicate nor skip a row. <c>trashed_at</c> is stored as unix ms, which the
    /// value converter makes a plain integer comparison.</summary>
    public async Task<Page<Node>> ListTrashedAsync(string? cursor, int limit, string? pathPrefix, CancellationToken ct)
    {
        // The prefix filter is raw SQL so its length is SQLite's own length(), in characters: C#'s Length
        // counts UTF-16 code units, and a name outside the BMP would make the two disagree.
        var source = string.IsNullOrEmpty(pathPrefix)
            ? db.Nodes
            : db.Nodes.FromSqlInterpolated(
                $"SELECT * FROM nodes WHERE trash_original_path IS NOT NULL AND substr(trash_original_path, 1, length({pathPrefix})) = {pathPrefix}");
        var query = source.AsNoTracking().Where(n => n.State == NodeState.Trashed);

        if (cursor is not null)
        {
            var (afterTrashedAt, afterId) = TrashCursor.Decode(cursor);
            query = query.Where(n =>
                n.TrashedAt < afterTrashedAt ||
                (n.TrashedAt == afterTrashedAt && string.Compare(n.Id, afterId) < 0));
        }

        var items = await query
            .OrderByDescending(n => n.TrashedAt)
            .ThenByDescending(n => n.Id)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nextCursor = items.Count == limit ? TrashCursor.Encode(items[^1]) : null;
        return new Page<Node>(items, nextCursor);
    }

    public async Task<IReadOnlyList<Node>> ListTrashedOlderThanAsync(DateTimeOffset cutoff, int limit, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .Where(n => n.State == NodeState.Trashed && n.TrashedAt != null && n.TrashedAt < cutoff)
            .OrderBy(n => n.TrashedAt)
            .ThenBy(n => n.Id)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task<Node?> GetTrashedByIdAsync(string id, CancellationToken ct) =>
        await db.Nodes.AsNoTracking()
            .FirstOrDefaultAsync(n => n.Id == id && n.State == NodeState.Trashed, ct)
            .ConfigureAwait(false);

    public async Task AddAsync(Node node, CancellationToken ct)
    {
        db.Nodes.Add(node);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Node node, CancellationToken ct)
    {
        db.DetachConflicting(node, static (tracked, incoming) => tracked.Id == incoming.Id);
        db.Nodes.Update(node);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var node = await db.Nodes.FirstOrDefaultAsync(n => n.Id == id, ct).ConfigureAwait(false);
        if (node is null)
        {
            return;
        }

        db.Nodes.Remove(node);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>DS §3.3: rewrites only the `path` column for <paramref name="oldRoot"/> and its descendants
    /// to the <paramref name="newRoot"/> prefix, in one UPDATE. It does NOT touch the moved node's own
    /// `Name`/`ParentId` — the caller updates those separately via <see cref="UpdateAsync"/>. `LIKE` is
    /// case-insensitive in SQLite for ASCII, so descendants are matched with an exact `substr` prefix
    /// comparison instead. Every length is SQLite's `length()`, in characters, never C#'s UTF-16
    /// <see cref="string.Length"/>: a name outside the BMP is one character to `substr` but two code units.
    ///
    /// <para>LIVE rows only (<c>state = 0</c>): a trashed node has left the tree, and its <c>path</c> is the
    /// snapshot of where it was when it was trashed — moving the folder it used to live in must not rewrite
    /// that, or the snapshot would stop agreeing with <c>trash_original_path</c> (FS §7).</para></summary>
    public async Task RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct)
    {
        var oldValue = oldRoot.Value;
        var newValue = newRoot.Value;
        var oldPrefix = oldValue + "/";

        await db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                 UPDATE nodes
                 SET path = {newValue} || substr(path, length({oldValue}) + 1)
                 WHERE state = 0
                   AND (path = {oldValue} OR substr(path, 1, length({oldPrefix})) = {oldPrefix})
                 """,
                ct)
            .ConfigureAwait(false);
    }

    public async IAsyncEnumerable<Node> StreamLiveFilesUnderAsync(VirtualPath root, string? afterPath, [EnumeratorCancellation] CancellationToken ct)
    {
        var lastPath = afterPath;

        while (true)
        {
            var query = LiveSubtreeQuery(root).Where(n => n.Kind == NodeKind.File);
            if (lastPath is not null)
            {
                var boundary = lastPath;
                query = query.Where(n => n.Path.CompareTo(boundary) > 0);
            }

            var batch = await query.OrderBy(n => n.Path).Take(StreamBatchSize).ToListAsync(ct).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var node in batch)
            {
                yield return node;
            }

            lastPath = batch[^1].Path;
            if (batch.Count < StreamBatchSize)
            {
                yield break;
            }
        }
    }

    /// <summary>Live nodes whose path starts with <paramref name="root"/> + "/", excluding root itself.
    /// Uses an exact `substr` prefix match rather than `LIKE`/`StartsWith` (case-insensitive for ASCII in
    /// SQLite) or a client-evaluated prefix, so it composes as ordinary SQL for further filtering/ordering.
    /// The length is SQLite's <c>length()</c>, in characters, not C#'s UTF-16 count.</summary>
    private IQueryable<Node> LiveSubtreeQuery(VirtualPath root)
    {
        var prefix = root.IsRoot ? "/" : root.Value + "/";

        return db.Nodes
            .FromSqlInterpolated($"SELECT * FROM nodes WHERE state = 0 AND substr(path, 1, length({prefix})) = {prefix}")
            .AsNoTracking();
    }
}

using System.Text;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Core.Services.S3Listing;

/// <summary>Turns a bucket + prefix + delimiter into one page of S3 keys and common prefixes, straight from
/// the index (FS §14.1, DS §10.2).
///
/// Two ordered streams are merged by key: files (whose key is the path below the bucket) and folders (whose
/// key is that path plus a trailing '/'). Both come from
/// <see cref="INodeRepository.ListLiveByPathRangeAsync"/> over the half-open path range the prefix defines,
/// so nothing outside the prefix is ever read. When a key has the delimiter in it past the prefix, the whole
/// subtree it names is folded into one common prefix and both streams RESTART just past that subtree — so a
/// folded folder costs one query, not one row per object in it, however deep it is.
///
/// Keys are compared by Unicode scalar value, which is the order of their UTF-8 bytes and therefore exactly
/// SQLite's BINARY collation on `path`; <see cref="string.CompareOrdinal"/> is NOT that order (it compares
/// UTF-16 units, putting supplementary characters before U+E000..U+FFFF).</summary>
public sealed class S3KeyLister(INodeRepository nodes, IBlobRepository blobs)
{
    public async Task<S3ListResult> ListAsync(S3ListRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.MaxKeys <= 0)
        {
            return new S3ListResult([], [], false, null);
        }

        var root = "/" + request.Bucket;
        var prefix = request.Prefix;
        var delimiter = string.IsNullOrEmpty(request.Delimiter) ? null : request.Delimiter;

        // Half-open bound: everything whose key starts with the prefix, and nothing else.
        var toExclusive = NextPrefix(root + "/" + prefix);
        var pageSize = request.MaxKeys + 1;

        var files = new KindStream(nodes, NodeKind.File, toExclusive, pageSize);
        var folders = new KindStream(nodes, NodeKind.Folder, toExclusive, pageSize);
        Restart(StartBound(root, request, delimiter));

        var emitted = new List<(string Key, Node Node)>();
        var commonPrefixes = new List<string>();
        var truncated = false;
        string? nextStartAfterKey = null;

        while (true)
        {
            var file = await files.PeekAsync(ct).ConfigureAwait(false);
            var folder = await folders.PeekAsync(ct).ConfigureAwait(false);

            // A row outside the bucket or past the prefix can only turn up with an unbounded upper end (a
            // prefix ending in U+10FFFF). The rows are ordered, so the first such row ends that stream.
            var fileKey = file is null ? null : KeyOf(root, prefix, file);
            var folderKey = folder is null ? null : KeyOf(root, prefix, folder);

            if (fileKey is null && folderKey is null)
            {
                break;
            }

            var takeFile = folderKey is null || (fileKey is not null && CompareKeys(fileKey, folderKey) <= 0);
            var stream = takeFile ? files : folders;
            var node = takeFile ? file! : folder!;
            var key = takeFile ? fileKey! : folderKey!;

            if (delimiter is not null && key.IndexOf(delimiter, prefix.Length, StringComparison.Ordinal) is var at && at >= 0)
            {
                var commonPrefix = key[..(at + delimiter.Length)];

                if (commonPrefixes.Count == 0 || !string.Equals(commonPrefixes[^1], commonPrefix, StringComparison.Ordinal))
                {
                    if (emitted.Count + commonPrefixes.Count == request.MaxKeys)
                    {
                        truncated = true;
                        break;
                    }

                    commonPrefixes.Add(commonPrefix);
                    nextStartAfterKey = commonPrefix;
                }

                Restart(NextPrefix(root + "/" + commonPrefix));
                continue;
            }

            stream.Consume();

            if (node.Kind == NodeKind.Folder && !request.IncludeFolderMarkers)
            {
                continue;
            }

            if (emitted.Count + commonPrefixes.Count == request.MaxKeys)
            {
                truncated = true;
                break;
            }

            emitted.Add((key, node));
            nextStartAfterKey = key;
        }

        var objects = await ResolveBlobsAsync(emitted, ct).ConfigureAwait(false);
        return new S3ListResult(objects, commonPrefixes, truncated, truncated ? nextStartAfterKey : null);

        void Restart(string? from)
        {
            files.RestartAt(from);
            folders.RestartAt(from);
        }
    }

    /// <summary>The exclusive upper bound of every string starting with <paramref name="value"/>: the same
    /// string with its last Unicode scalar incremented, or null when nothing can follow it (an empty string,
    /// or one ending in U+10FFFF).</summary>
    public static string? NextPrefix(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (value.Length == 0)
        {
            return null;
        }

        Rune.DecodeLastFromUtf16(value, out var last, out var charsConsumed);
        var next = last.Value + 1;

        // D800..DFFF are not scalar values, so the successor of U+D7FF is U+E000.
        if (next == 0xD800)
        {
            next = 0xE000;
        }

        return next > 0x10FFFF
            ? null
            : string.Concat(value.AsSpan(0, value.Length - charsConsumed), new Rune(next).ToString());
    }

    /// <summary>Where both streams start: the prefix, unless a start-after key pushes them further. A
    /// start-after key that ends with the delimiter names a folded subtree, so the whole subtree is skipped;
    /// otherwise the bound is that key plus NUL, which no name can contain (FS §3.1) and which is therefore
    /// the immediate successor of the key.</summary>
    private static string? StartBound(string root, S3ListRequest request, string? delimiter)
    {
        var prefixBound = root + "/" + request.Prefix;

        if (request.StartAfterKey is not { Length: > 0 } startAfter)
        {
            return prefixBound;
        }

        var bound = delimiter is not null && startAfter.EndsWith(delimiter, StringComparison.Ordinal)
            ? NextPrefix(root + "/" + startAfter)
            : root + "/" + startAfter + "\0";

        if (bound is null)
        {
            return null;
        }

        return CompareKeys(bound, prefixBound) >= 0 ? bound : prefixBound;
    }

    /// <summary>The node's S3 key, or null when the node is not an entry of this listing at all.</summary>
    private static string? KeyOf(string root, string prefix, Node node)
    {
        if (node.Path.Length <= root.Length || !node.Path.StartsWith(root + "/", StringComparison.Ordinal))
        {
            return null;
        }

        var key = node.Path[(root.Length + 1)..];
        if (node.Kind == NodeKind.Folder)
        {
            key += "/";
        }

        return key.StartsWith(prefix, StringComparison.Ordinal) ? key : null;
    }

    /// <summary>Ordering by Unicode scalar value — the order of the UTF-8 bytes SQLite compares.</summary>
    private static int CompareKeys(string left, string right)
    {
        var a = left.EnumerateRunes();
        var b = right.EnumerateRunes();

        while (true)
        {
            var hasA = a.MoveNext();
            var hasB = b.MoveNext();

            if (!hasA)
            {
                return hasB ? -1 : 0;
            }

            if (!hasB)
            {
                return 1;
            }

            var difference = a.Current.Value - b.Current.Value;
            if (difference != 0)
            {
                return difference;
            }
        }
    }

    /// <summary>One <see cref="IBlobRepository.GetByIdsAsync"/> for the whole page, never one per row.</summary>
    private async Task<IReadOnlyList<S3ListEntry>> ResolveBlobsAsync(
        List<(string Key, Node Node)> emitted,
        CancellationToken ct)
    {
        var ids = emitted
            .Select(e => e.Node.BlobId)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var byId = new Dictionary<string, Blob>(StringComparer.Ordinal);

        if (ids.Length > 0)
        {
            foreach (var blob in await blobs.GetByIdsAsync(ids, ct).ConfigureAwait(false))
            {
                byId[blob.Id] = blob;
            }
        }

        return
        [
            .. emitted.Select(e => new S3ListEntry(
                e.Key,
                e.Node,
                e.Node.BlobId is { } id && byId.TryGetValue(id, out var blob) ? blob : null)),
        ];
    }

    /// <summary>One kind's rows, in key order, fetched a page at a time and restartable at any bound. A page
    /// short of <paramref name="pageSize"/> is the last one, so a page of <c>MaxKeys + 1</c> tells the caller
    /// whether the listing is truncated without a second round trip.</summary>
    private sealed class KindStream(INodeRepository nodes, NodeKind kind, string? toExclusive, int pageSize)
    {
        private readonly List<Node> _buffer = [];
        private int _index;
        private string? _from;
        private bool _exhausted = true;

        public void RestartAt(string? from)
        {
            _buffer.Clear();
            _index = 0;
            _from = from;
            _exhausted = from is null;
        }

        public async Task<Node?> PeekAsync(CancellationToken ct)
        {
            while (_index >= _buffer.Count)
            {
                if (_exhausted)
                {
                    return null;
                }

                var page = await nodes
                    .ListLiveByPathRangeAsync(kind, _from!, toExclusive, pageSize, ct)
                    .ConfigureAwait(false);

                _buffer.Clear();
                _buffer.AddRange(page);
                _index = 0;

                if (page.Count < pageSize)
                {
                    _exhausted = true;
                }

                if (page.Count == 0)
                {
                    return null;
                }

                // NUL cannot occur in a name (FS §3.1), so this is the sort key immediately after the last row.
                _from = SortKeyOf(page[^1]) + "\0";
            }

            return _buffer[_index];
        }

        public void Consume() => _index++;

        private static string SortKeyOf(Node node) => node.Kind == NodeKind.Folder ? node.Path + "/" : node.Path;
    }
}

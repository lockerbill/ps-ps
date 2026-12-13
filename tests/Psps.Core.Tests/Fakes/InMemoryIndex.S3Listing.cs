using System.Text;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Core.Tests.Fakes;

public sealed partial class InMemoryIndex
{
    /// <summary>Number of <see cref="INodeRepository.ListLiveByPathRangeAsync"/> calls, for tests asserting
    /// that a folded subtree costs one query rather than one per row.</summary>
    public int RangeQueryCount { get; private set; }

    /// <summary>Mirrors the real repository's S3 listing range query: live non-volume nodes of one kind whose
    /// sort key (the path, plus a trailing '/' for a folder) falls in the half-open range, ordered by that key
    /// in <em>UTF-8 byte</em> order — which is what SQLite's BINARY collation compares, and which differs from
    /// <see cref="StringComparer.Ordinal"/> (UTF-16 order) above the BMP.</summary>
    Task<IReadOnlyList<Node>> INodeRepository.ListLiveByPathRangeAsync(
        NodeKind kind,
        string fromInclusive,
        string? toExclusive,
        int limit,
        CancellationToken ct)
    {
        RangeQueryCount++;

        IReadOnlyList<Node> result =
        [
            .. _nodes.Values
                .Where(n => n.State == NodeState.Live && n.Kind == kind && n.ParentId is not null)
                .Select(n => (Node: n, Key: SortKeyOf(n)))
                .Where(x => Utf8ByteOrderComparer.Instance.Compare(x.Key, fromInclusive) >= 0
                            && (toExclusive is null || Utf8ByteOrderComparer.Instance.Compare(x.Key, toExclusive) < 0))
                .OrderBy(x => x.Key, Utf8ByteOrderComparer.Instance)
                .Take(limit)
                .Select(x => x.Node),
        ];

        return Task.FromResult(result);
    }

    private static string SortKeyOf(Node node) => node.Kind == NodeKind.Folder ? node.Path + "/" : node.Path;
}

/// <summary>Byte-order comparison of the UTF-8 encoding of two strings — SQLite's BINARY collation.</summary>
internal sealed class Utf8ByteOrderComparer : IComparer<string>
{
    public static Utf8ByteOrderComparer Instance { get; } = new();

    public int Compare(string? x, string? y) =>
        Encoding.UTF8.GetBytes(x ?? string.Empty).AsSpan()
            .SequenceCompareTo(Encoding.UTF8.GetBytes(y ?? string.Empty).AsSpan());
}

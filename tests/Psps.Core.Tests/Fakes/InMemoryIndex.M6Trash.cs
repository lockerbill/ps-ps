using System.Globalization;
using System.Text;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Core.Tests.Fakes;

/// <summary>The trash queries <see cref="Psps.Core.Services.TrashService"/> needs, with the same ordering
/// and the same cursor shape as <c>NodeRepository</c>: newest first (<c>trashed_at</c> then <c>id</c>,
/// both descending) and base64url of <c>&lt;trashedAtUnixMs&gt;|&lt;id&gt;</c>.</summary>
public sealed partial class InMemoryIndex
{
    Task<Page<Node>> INodeRepository.ListTrashedAsync(string? cursor, int limit, string? pathPrefix, CancellationToken ct)
    {
        var ordered = _nodes.Values
            .Where(n => n.State == NodeState.Trashed)
            .Where(n => pathPrefix is null || (n.TrashOriginalPath?.StartsWith(pathPrefix, StringComparison.Ordinal) ?? false))
            .OrderByDescending(n => n.TrashedAt ?? DateTimeOffset.UnixEpoch)
            .ThenByDescending(n => n.Id, StringComparer.Ordinal)
            .ToList();

        if (cursor is not null)
        {
            var (afterTrashedAt, afterId) = DecodeTrashCursor(cursor);
            ordered = ordered
                .Where(n =>
                {
                    var at = n.TrashedAt ?? DateTimeOffset.UnixEpoch;
                    return at < afterTrashedAt || (at == afterTrashedAt && string.CompareOrdinal(n.Id, afterId) < 0);
                })
                .ToList();
        }

        var page = ordered.Take(limit).ToList();
        var nextCursor = page.Count == limit && ordered.Count > limit ? EncodeTrashCursor(page[^1]) : null;
        return Task.FromResult(new Page<Node>(page, nextCursor));
    }

    Task<IReadOnlyList<Node>> INodeRepository.ListTrashedOlderThanAsync(DateTimeOffset cutoff, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Node>>(
        [
            .. _nodes.Values
                .Where(n => n.State == NodeState.Trashed && n.TrashedAt is not null && n.TrashedAt < cutoff)
                .OrderBy(n => n.TrashedAt)
                .ThenBy(n => n.Id, StringComparer.Ordinal)
                .Take(limit),
        ]);

    Task<Node?> INodeRepository.GetTrashedByIdAsync(string id, CancellationToken ct)
    {
        var node = _nodes.GetValueOrDefault(id);
        return Task.FromResult(node is not null && node.State == NodeState.Trashed ? Snapshot(node) : null);
    }

    private static string EncodeTrashCursor(Node node) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(
            (node.TrashedAt ?? DateTimeOffset.UnixEpoch).ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture) + "|" + node.Id));

    private static (DateTimeOffset TrashedAt, string Id) DecodeTrashCursor(string cursor)
    {
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
        var separator = decoded.IndexOf('|', StringComparison.Ordinal);
        return (
            DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(decoded[..separator], CultureInfo.InvariantCulture)),
            decoded[(separator + 1)..]);
    }
}

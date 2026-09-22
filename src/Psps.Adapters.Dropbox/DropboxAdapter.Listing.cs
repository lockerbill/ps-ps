using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Dropbox;

/// <summary>Listing (DS §7.5): <c>files/list_folder {path, recursive, limit: 2000}</c> then
/// <c>files/list_folder/continue {cursor}</c> until <c>has_more</c> is false, sorted ordinal in memory.
///
/// <para><b>Recursion is Dropbox's own</b> (<c>recursive: true</c>): one flat stream of every descendant in
/// no promised order, and — for a folder other than the account root — the listed folder itself among them.
/// The adapter re-roots each entry onto the partition and puts the whole set back into the order every
/// other adapter yields: depth-first, each folder's children ordinal by name. That order is exactly the
/// ordinal, segment-by-segment order of the paths, so it is one sort rather than a tree walk — and an entry
/// whose ancestor Dropbox did not list still lands in the right place.</para>
///
/// <para><b>Spelling.</b> Only the LAST component of <c>path_display</c> is promised the stored casing, so an
/// entry's own name comes from its own <c>name</c>, and each ancestor's from the ancestor's OWN entry (keyed
/// by <c>path_lower</c>, the one spelling that is consistent across a listing). A descendant whose
/// <c>path_display</c> spells <c>docs</c> where the folder's entry says <c>Docs</c> therefore still sorts
/// under <c>Docs</c>, not beside it. Everything is NFC (ADR-0015).</para>
///
/// <para><b>Memory.</b> The whole listing is collected before anything is yielded, which is what "sorted"
/// costs. It is metadata only — never content — roughly 1 KB per entry, and only one list of it is alive
/// while the caller enumerates (the raw entries are drained as they are converted). A recursive listing of a
/// very large tree is correspondingly large, because Dropbox's own recursion gives no per-folder boundary to
/// sort at; a per-folder walk (as OneDrive's) is the fallback if partitions of more than ~250 000 entries
/// come into scope (DS §7.5).</para>
///
/// <para>A folder that is not there yields nothing rather than throwing. A failure on a CONTINUATION page is
/// never read that way: a listing that stopped half-way would make a rescan believe the rest had been
/// deleted, so it surfaces.</para></summary>
internal sealed partial class DropboxAdapter
{
    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        // Collected in a helper rather than here: a local of an async iterator is hoisted into its state
        // machine and would keep the raw entries alive for as long as the caller is still enumerating.
        var infos = await CollectAsync(prefix, recursive, ct).ConfigureAwait(false);

        foreach (var info in infos)
        {
            ct.ThrowIfCancellationRequested();
            yield return info;
        }
    }

    /// <summary>The listing as sorted <see cref="ObjectInfo"/>s. The raw entries are drained as they are
    /// converted and dropped when this returns, so only ONE list of the listing is alive while the caller
    /// enumerates it.</summary>
    private async Task<List<ObjectInfo>> CollectAsync(ProviderPath prefix, bool recursive, CancellationToken ct)
    {
        var api = Api(prefix);
        var entries = await ReadListingAsync(api, recursive, ct).ConfigureAwait(false);

        var infos = recursive ? ReRoot(prefix, api, entries) : Children(prefix, entries);
        infos.Sort(static (a, b) => ComparePaths(a.Path, b.Path));
        return infos;
    }

    /// <summary>Every page of one listing. Only the FIRST page's not-found means "no such folder".</summary>
    private async Task<List<DropboxEntry>> ReadListingAsync(string api, bool recursive, CancellationToken ct)
    {
        var entries = new List<DropboxEntry>();

        DropboxListPage page;
        try
        {
            // Retried: a listing changes nothing.
            page = await RpcAsync(
                "files/list_folder",
                new JsonObject { ["path"] = api, ["recursive"] = recursive, ["limit"] = _limits.PageSize },
                retry: true,
                "list objects",
                DropboxJson.ReadListPage,
                ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            return entries; // nothing has ever been written here.
        }

        for (var pages = 1; ; pages++)
        {
            entries.AddRange(page.Entries.Where(e => e.Kind != DropboxEntryKind.Deleted));

            if (!page.HasMore)
            {
                return entries;
            }

            // A circuit breaker, not a policy: DropboxLimits.MaxListPages is far above anything a real
            // account can hold in one listing, so reaching it means paging is not going to terminate.
            if (pages >= _limits.MaxListPages)
            {
                throw new StorageException(
                    Provider,
                    $"list objects failed: the folder listing did not end after {_limits.MaxListPages} pages.");
            }

            // Retried: continuing a cursor changes nothing, and a cursor can be read twice.
            page = await RpcAsync(
                "files/list_folder/continue",
                new JsonObject { ["cursor"] = page.Cursor },
                retry: true,
                "list objects",
                DropboxJson.ReadListPage,
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>A plain listing: every entry is a direct child, named by its own <c>name</c>.</summary>
    private static List<ObjectInfo> Children(ProviderPath folder, List<DropboxEntry> entries)
    {
        var infos = new List<ObjectInfo>(entries.Count);
        while (Take(entries) is { } entry)
        {
            infos.Add(ToObjectInfo(folder.Combine(DropboxPaths.Nfc(entry.Name)), entry));
        }

        return infos;
    }

    /// <summary>A recursive listing, re-rooted onto <paramref name="prefix"/>. Depth is counted in segments
    /// of <c>path_lower</c> against the listed folder's own, so neither the partition root's casing nor
    /// Dropbox's lower-casing rules need to agree with ours.</summary>
    private static List<ObjectInfo> ReRoot(ProviderPath prefix, string api, List<DropboxEntry> entries)
    {
        var baseDepth = api.Split('/', StringSplitOptions.RemoveEmptyEntries).Length;

        // Each folder's own name, by its lower-cased path: where an ancestor's stored spelling comes from.
        // Names only, so the map keeps nothing of the entries alive.
        var folderNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.IsFolder && entry.LowerPath is { } lower)
            {
                folderNames[Key(Segments(lower))] = entry.Name;
            }
        }

        var infos = new List<ObjectInfo>(entries.Count);
        while (Take(entries) is { } entry)
        {
            if (entry.LowerPath is not { } lowerPath)
            {
                continue;
            }

            var lower = Segments(lowerPath);
            if (lower.Length <= baseDepth)
            {
                continue; // the listed folder itself, which a recursive listing includes.
            }

            var display = entry.PathDisplay is { } shown ? Segments(shown) : [];
            var path = prefix;

            for (var depth = baseDepth; depth < lower.Length - 1; depth++)
            {
                var name = folderNames.TryGetValue(Key(lower[..(depth + 1)]), out var ancestor)
                    ? ancestor
                    : display.Length == lower.Length ? display[depth] : lower[depth];

                path = path.Combine(DropboxPaths.Nfc(name));
            }

            infos.Add(ToObjectInfo(path.Combine(DropboxPaths.Nfc(entry.Name)), entry));
        }

        return infos;
    }

    /// <summary>Removes and returns the LAST entry (O(1)), so each raw entry becomes collectable as soon as it
    /// has been converted; null once the list is empty. The order does not matter — the result is sorted.</summary>
    private static DropboxEntry? Take(List<DropboxEntry> entries)
    {
        if (entries.Count == 0)
        {
            entries.TrimExcess();
            return null;
        }

        var last = entries[^1];
        entries.RemoveAt(entries.Count - 1);
        return last;
    }

    private static string[] Segments(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string Key(string[] segments) => string.Join('/', segments);

    /// <summary>Depth-first, children ordinal: compare segment by segment, a parent before its children.</summary>
    private static int ComparePaths(ProviderPath a, ProviderPath b)
    {
        var left = a.Segments;
        var right = b.Segments;

        for (var i = 0; i < Math.Min(left.Length, right.Length); i++)
        {
            var order = StringComparer.Ordinal.Compare(left[i], right[i]);
            if (order != 0)
            {
                return order;
            }
        }

        return left.Length.CompareTo(right.Length);
    }
}

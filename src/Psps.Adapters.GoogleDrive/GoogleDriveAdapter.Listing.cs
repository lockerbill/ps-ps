using System.Runtime.CompilerServices;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Listing (DS §7.3): a folder's children paged with <c>pageSize=1000</c> and a
/// <c>nextPageToken</c>, sorted ordinal by name in memory, then — when the caller asked for it — each
/// subfolder walked depth-first.
///
/// <para>The sort is done here rather than asked of Drive on purpose. Drive's <c>orderBy=name</c> is a
/// locale-aware collation that puts <c>B</c> before <c>a</c>; every other adapter and every caller in Core
/// compares provider paths with <see cref="StringComparer.Ordinal"/>, and a listing that disagreed with them
/// would make a rescan report phantom moves.</para>
///
/// <para>Duplicates collapse here too: Drive allows two children of one folder to share a name, ps-ps' tree
/// does not, so the oldest is the entry and the rest are silently skipped. They are NOT deleted — the list
/// of code paths allowed to delete a provider object is closed (FS §7), and a rescan is where a duplicate
/// gets reported as an import conflict.</para></summary>
internal sealed partial class GoogleDriveAdapter
{
    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        var folderId = await _folders.ResolveAsync(prefix, createMissing: false, ct).ConfigureAwait(false);
        if (folderId is null)
        {
            yield break; // nothing has ever been written here; an empty listing, not a failure.
        }

        await foreach (var entry in WalkAsync(prefix, folderId, recursive, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    private async IAsyncEnumerable<ObjectInfo> WalkAsync(
        ProviderPath folder,
        string folderId,
        bool recursive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var (info, id) in await ChildrenAsync(folder, folderId, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            yield return info;

            if (!recursive || !info.IsFolder)
            {
                continue;
            }

            await foreach (var nested in WalkAsync(info.Path, id, recursive, ct).ConfigureAwait(false))
            {
                yield return nested;
            }
        }
    }

    /// <summary>Every child of one folder, de-duplicated and ordinal-sorted. The whole folder is collected
    /// before anything is yielded, which is what "sorted" costs: a page is a thousand names and the sort
    /// cannot start until the last page has arrived. It is metadata only — never content — so the memory is
    /// bounded by how many files the user put in one folder, not by how large they are.</summary>
    private async Task<List<(ObjectInfo Info, string Id)>> ChildrenAsync(ProviderPath folder, string folderId, CancellationToken ct)
    {
        var byName = new Dictionary<string, DriveFile>(StringComparer.Ordinal);
        string? pageToken = null;

        do
        {
            var page = await _folders
                .ListAsync(GoogleDriveQueries.ChildrenOf(folderId), _limits.PageSize, pageToken, "list objects", ct)
                .ConfigureAwait(false);

            foreach (var file in page.Files ?? [])
            {
                if (file.Name is not { Length: > 0 } name || file.Id is not { Length: > 0 })
                {
                    continue;
                }

                byName[name] = byName.TryGetValue(name, out var incumbent)
                    ? FolderIdCache.Oldest([incumbent, file])!
                    : file;
            }

            pageToken = page.NextPageToken;
        }
        while (!string.IsNullOrEmpty(pageToken));

        var entries = new List<(ObjectInfo Info, string Id)>(byName.Count);
        foreach (var file in byName.Values)
        {
            entries.Add((ToObjectInfo(folder.Combine(file.Name), file), file.Id));
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Info.Path.Name, b.Info.Path.Name));
        return entries;
    }
}

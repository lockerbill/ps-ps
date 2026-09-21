using System.Runtime.CompilerServices;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.OneDrive;

/// <summary>Listing (DS §7.4): a folder's children paged with <c>$top=200</c> and <c>@odata.nextLink</c>,
/// sorted ordinal by name in memory, then — when the caller asked for it — each subfolder walked
/// depth-first.
///
/// <para>The sort is done here rather than asked of Graph on purpose. Graph does not promise an order for
/// <c>children</c> at all, and the orders it does offer are locale-aware collations that put <c>B</c> before
/// <c>a</c>; every other adapter and every caller in Core compares provider paths with
/// <see cref="StringComparer.Ordinal"/>, and a listing that disagreed with them would make a rescan report
/// phantom moves.</para>
///
/// <para>A folder that is not there yields nothing rather than throwing: nothing has ever been written under
/// it, which is an empty listing, not a failure — and a subfolder that vanishes mid-walk (a delete running
/// beside a rescan) is skipped for the same reason.</para></summary>
internal sealed partial class OneDriveAdapter
{
    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var entry in WalkAsync(prefix, recursive, ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    private async IAsyncEnumerable<ObjectInfo> WalkAsync(
        ProviderPath folder,
        bool recursive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var info in await ChildrenAsync(folder, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            yield return info;

            if (!recursive || !info.IsFolder)
            {
                continue;
            }

            await foreach (var nested in WalkAsync(info.Path, recursive, ct).ConfigureAwait(false))
            {
                yield return nested;
            }
        }
    }

    /// <summary>Every child of one folder, ordinal-sorted. The whole folder is collected before anything is
    /// yielded, which is what "sorted" costs: the sort cannot start until the last page has arrived. It is
    /// metadata only — never content — so the memory is bounded by how many files the user put in one
    /// folder, not by how large they are.</summary>
    private async Task<List<ObjectInfo>> ChildrenAsync(ProviderPath folder, CancellationToken ct)
    {
        var entries = new List<ObjectInfo>();
        var url = _client.PathResource(Full(folder), "children", $"?$top={_limits.PageSize}&$select={SelectFields}");

        while (url is not null)
        {
            var next = url;

            string body;
            try
            {
                body = await RequestAsync(() => new HttpRequestMessage(HttpMethod.Get, next), retry: true, "list objects", ct)
                    .ConfigureAwait(false);
            }
            catch (StorageNotFoundException)
            {
                return []; // nothing has ever been written here.
            }

            var (items, nextLink) = GraphJson.ReadChildren(body, "list objects");
            foreach (var item in items)
            {
                // DS §5 / ADR-0015: the PROVIDER's spelling, NFC-normalised, is what becomes the path.
                entries.Add(ToObjectInfo(folder.Combine(Nfc(item.Name)), item));
            }

            url = nextLink;
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path.Name, b.Path.Name));
        return entries;
    }
}

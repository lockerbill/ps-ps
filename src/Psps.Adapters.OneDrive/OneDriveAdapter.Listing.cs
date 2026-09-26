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
        var url = new Uri(_client.PathResource(Full(folder), "children", $"?$top={_limits.PageSize}&$select={SelectFields}"));

        for (var page = 0; ; page++)
        {
            // A circuit breaker, not a policy: OneDriveLimits.MaxListPages is far above anything a real
            // drive can hold in one folder, so reaching it means the paging loop is not going to terminate.
            if (page >= _limits.MaxListPages)
            {
                throw new StorageException(
                    Provider,
                    $"list objects failed: the folder listing did not end after {_limits.MaxListPages} pages.");
            }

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
                entries.Add(ToObjectInfo(folder.Combine(Nfc.Of(item.Name)), item));
            }

            if (nextLink is null)
            {
                break;
            }

            url = NextPage(nextLink, next);
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path.Name, b.Path.Name));
        return entries;
    }

    /// <summary>Checks a continuation link before the bearer token goes on it. <c>@odata.nextLink</c> is a
    /// URL out of a response BODY, and the next request carries the account's access token — so a Graph bug,
    /// a compromised front door or a proxy rewriting the field would otherwise be enough to have ps-ps post
    /// that token to a host of someone else's choosing. It has to be absolute, HTTPS, and on the same host
    /// as the page it continues.</summary>
    private static Uri NextPage(string nextLink, Uri current)
    {
        if (!Uri.TryCreate(nextLink, UriKind.Absolute, out var next)
            || !string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !string.Equals(next.Host, current.Host, StringComparison.OrdinalIgnoreCase))
        {
            // Never the link itself: it travels out to the API surface, and a rewritten one is the last
            // thing that should be echoed back.
            throw new StorageException(
                Provider,
                "list objects failed: the provider's next-page link did not stay on the same host.");
        }

        return next;
    }
}

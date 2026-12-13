using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;
using Psps.Core.Uploads;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace Psps.Adapters.GoogleDrive;

/// <summary>Provider path → Drive folder id, cached in memory (DS §5.2). Drive has no paths: every level of
/// <c>a/b/c</c> costs a <c>files.list</c> by name and parent, which is both slow and rate-limited, so a
/// partition that did not cache would spend most of its quota walking folders.
///
/// <para>Creation is serialised per path by a <see cref="KeyedAsyncLock"/>. Without it, sixteen uploads into
/// the same new folder would issue sixteen <c>files.create</c> calls and Drive — which allows duplicate
/// names — would create sixteen folders; the adapter would then pick the oldest and the other fifteen would
/// hold orphaned uploads.</para>
///
/// <para>Duplicates that already exist are resolved the same way everywhere in this adapter: the OLDEST
/// <c>createdTime</c> wins and the rest are ignored (reported as import conflicts by a rescan, never deleted
/// — FS §7 lists every path allowed to delete a provider object and this is not one).</para>
///
/// <para>A cached id can go stale: something outside ps-ps deletes the folder and every call under it
/// answers 404. The first 404 evicts that subtree and the resolution is retried once from the nearest live
/// ancestor; a second 404 is a real one and surfaces.</para></summary>
internal sealed class FolderIdCache(GoogleDriveClient client, GoogleDrivePipeline pipeline, string baseFolderId, string rootName, ILogger logger)
{
    /// <summary>How many same-named siblings a by-name lookup asks for. Drive is asked to order by
    /// <c>createdTime</c>, so one would do; a handful is asked for anyway so that "the oldest wins" is
    /// decided from the values rather than from trusting the server's ordering.</summary>
    private const int DuplicateProbe = 10;

    private readonly ConcurrentDictionary<string, string> _ids = new(StringComparer.Ordinal);
    private readonly KeyedAsyncLock _locks = new();

    /// <summary>The folder id for <paramref name="path"/>, or null when it does not exist and
    /// <paramref name="createMissing"/> is false.</summary>
    public Task<string?> ResolveAsync(ProviderPath path, bool createMissing, CancellationToken ct) =>
        ResolveCoreAsync(path, createMissing, allowRetry: true, ct);

    /// <summary>Forgets <paramref name="prefix"/> and everything under it. Called after a move or a delete:
    /// the ids are still valid Drive ids, but they no longer answer to these paths.</summary>
    public void Invalidate(ProviderPath prefix)
    {
        if (prefix.IsRoot)
        {
            _ids.Clear();
            return;
        }

        var self = prefix.Value;
        var under = self + "/";

        foreach (var key in _ids.Keys)
        {
            if (string.Equals(key, self, StringComparison.Ordinal) || key.StartsWith(under, StringComparison.Ordinal))
            {
                _ids.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The single file or folder called <paramref name="name"/> in <paramref name="parentId"/>, or
    /// null. Drive's by-name lookup may match regardless of case, so the oldest match spelled EXACTLY as asked
    /// (ordinal, NFC) wins, as in <see cref="ResolveSegmentAsync"/>. With no exact match the oldest of all
    /// is returned: the caller reports its own spelling, which is how a case-only difference is seen
    /// (ADR-0025, ADR-0031).</summary>
    public async Task<DriveFile?> FindChildAsync(string parentId, string name, CancellationToken ct)
    {
        var matches = await ListAsync(GoogleDriveQueries.ChildNamed(parentId, name), pageSize: DuplicateProbe, pageToken: null, "stat object", ct)
            .ConfigureAwait(false);

        var files = matches.Files ?? [];
        var wanted = Nfc.Of(name);

        return Oldest(files.Where(f => string.Equals(Nfc.Of(f.Name ?? string.Empty), wanted, StringComparison.Ordinal)).ToList())
            ?? Oldest(files);
    }

    /// <summary>One page of a <c>files.list</c>. Every listing in the adapter goes through here, so the
    /// <c>fields</c> mask, the page size and the pipeline are stated once.</summary>
    public async Task<Google.Apis.Drive.v3.Data.FileList> ListAsync(string query, int pageSize, string? pageToken, string operation, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(query);

        return await pipeline.ExecuteAsync(
            token =>
            {
                var request = client.Service.Files.List();
                request.Q = query;
                request.PageSize = pageSize;
                request.PageToken = pageToken;
                request.Fields = GoogleDriveQueries.ListFields;
                request.OrderBy = "createdTime";
                request.SupportsAllDrives = true;
                request.IncludeItemsFromAllDrives = true;
                return request.ExecuteAsync(token);
            },
            retry: true,
            operation,
            ct).ConfigureAwait(false);
    }

    /// <summary>Drive allows duplicate names, so "the object at this path" has to be defined: the oldest
    /// <c>createdTime</c>, with the id as a tie-break so the choice is stable across calls even when two
    /// files were created in the same millisecond (DS §7.3).</summary>
    public static DriveFile? Oldest(IList<DriveFile>? files)
    {
        DriveFile? best = null;

        foreach (var candidate in files ?? [])
        {
            if (best is null || Precedes(candidate, best))
            {
                best = candidate;
            }
        }

        return best;
    }

    private static bool Precedes(DriveFile candidate, DriveFile incumbent)
    {
        var a = candidate.CreatedTimeDateTimeOffset;
        var b = incumbent.CreatedTimeDateTimeOffset;

        if (a != b)
        {
            // A file whose createdTime the caller did not ask for sorts last: it cannot win a comparison
            // it has no value for.
            return b is null || (a is not null && a < b);
        }

        return string.CompareOrdinal(candidate.Id, incumbent.Id) < 0;
    }

    private async Task<string?> ResolveCoreAsync(ProviderPath path, bool createMissing, bool allowRetry, CancellationToken ct)
    {
        if (_ids.TryGetValue(path.Value, out var cached))
        {
            return cached;
        }

        // The partition root is just another level: the folder called <rootName> inside whatever the config
        // named as the base (My Drive by default). Resolving it through the same locked, cached path means
        // "ps-ps" is looked up once per adapter and created exactly once when two uploads race a new
        // partition's very first write.
        string parentId;
        if (path.IsRoot)
        {
            parentId = baseFolderId;
        }
        else
        {
            var resolved = await ResolveCoreAsync(path.Parent, createMissing, allowRetry, ct).ConfigureAwait(false);
            if (resolved is null)
            {
                return null;
            }

            parentId = resolved;
        }

        var parentWasCached = !path.IsRoot && _ids.ContainsKey(path.Parent.Value);

        try
        {
            return await ResolveSegmentAsync(path, parentId, path.IsRoot ? rootName : path.Name, createMissing, ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException) when (allowRetry && parentWasCached)
        {
            // The cached parent id is stale — something outside ps-ps deleted the folder. Drop the subtree
            // and resolve it again from whatever is still alive above it, once.
            logger.LogInformation("Drive folder id for {ProviderPath} was stale; re-resolving.", path.Parent.Value);
            Invalidate(path.Parent);
            return await ResolveCoreAsync(path, createMissing, allowRetry: false, ct).ConfigureAwait(false);
        }
    }

    private async Task<string?> ResolveSegmentAsync(ProviderPath path, string parentId, string name, bool createMissing, CancellationToken ct)
    {
        using var _ = await _locks.AcquireAsync(path.Value, ct).ConfigureAwait(false);

        // Someone else may have resolved — or created — this very path while we waited for the lock.
        if (_ids.TryGetValue(path.Value, out var cached))
        {
            return cached;
        }

        var existing = await ListAsync(
                GoogleDriveQueries.ChildFolderNamed(parentId, name),
                pageSize: DuplicateProbe,
                pageToken: null,
                "resolve folder",
                ct)
            .ConfigureAwait(false);

        // ADR-0025: Drive's by-name lookup may match regardless of case, so the folders found are split into
        // the ones carrying EXACTLY the requested name (ordinal, NFC) and case-only variants. Only an exact
        // one is ever this path's folder — the oldest of them, as everywhere else. The partition root's own
        // name is the operator's configuration, not a ps-ps name, and is taken as found.
        var files = existing.Files ?? [];
        var exact = path.IsRoot
            ? files
            : files.Where(f => string.Equals(Nfc.Of(f.Name ?? string.Empty), name, StringComparison.Ordinal)).ToList();

        var folder = Oldest(exact);
        if (folder?.Id is { Length: > 0 } id)
        {
            _ids[path.Value] = id;
            return id;
        }

        var caseVariantExists = exact.Count < files.Count;

        if (!createMissing)
        {
            // A read asking for Docs where only docs exists: Docs does not exist under that spelling, and
            // nothing is cached, so a later create is judged afresh.
            return null;
        }

        if (caseVariantExists)
        {
            // Creating Docs beside docs would give ps-ps a folder the provider cannot tell from another one,
            // and resolving to docs would silently merge two of ps-ps' folders. Refused; nothing is created.
            // The message names neither the path nor a token: it travels out to the API surface.
            throw new StorageConflictException(
                GoogleDriveErrors.Provider,
                "create folder failed: the folder name differs from an existing folder's only by case, and the provider's lookup treats the two as one name.");
        }

        var created = await pipeline.ExecuteAsync(
            token =>
            {
                var request = client.Service.Files.Create(new DriveFile
                {
                    Name = name,
                    MimeType = GoogleDriveLimits.FolderMime,
                    Parents = [parentId],
                });
                request.Fields = "id";
                request.SupportsAllDrives = true;
                return request.ExecuteAsync(token);
            },
            retry: true,
            "create folder",
            ct).ConfigureAwait(false);

        if (created?.Id is not { Length: > 0 } newId)
        {
            throw new StorageException(GoogleDriveErrors.Provider, "create folder failed: the provider returned no id.");
        }

        _ids[path.Value] = newId;
        return newId;
    }
}

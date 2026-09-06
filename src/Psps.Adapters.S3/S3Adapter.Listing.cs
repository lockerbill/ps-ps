using System.Runtime.CompilerServices;
using Amazon.S3.Model;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.S3;

/// <summary>Listing (DS §7.2): <c>ListObjectsV2</c> over the prefix, paginated. A non-recursive listing
/// asks for a delimiter and turns the returned <c>CommonPrefixes</c> into folders; a recursive one takes
/// every key and synthesises each intermediate folder the first time it appears, because on S3 a folder is
/// only ever implied by the keys beneath it (plus the empty marker of ADR-0018).</summary>
internal sealed partial class S3Adapter
{
    public async IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, [EnumeratorCancellation] CancellationToken ct)
    {
        var listPrefix = prefix.IsRoot ? _rootPrefix : Key(prefix) + "/";
        var rootDepth = prefix.IsRoot ? 0 : prefix.Segments.Length;
        var seenFolders = new HashSet<string>(StringComparer.Ordinal);
        string? continuation = null;

        do
        {
            var request = new ListObjectsV2Request
            {
                BucketName = _bucket,
                Prefix = listPrefix,
                ContinuationToken = continuation,
                Delimiter = recursive ? null : "/",
            };

            var response = await _pipeline
                .ExecuteAsync(token => _client.ListObjectsV2Async(request, token), retry: true, "list objects", ct)
                .ConfigureAwait(false);

            foreach (var entry in recursive ? Recursive(response, listPrefix, rootDepth, seenFolders) : NonRecursive(response, listPrefix))
            {
                ct.ThrowIfCancellationRequested();
                yield return entry;
            }

            continuation = response.IsTruncated == true ? response.NextContinuationToken : null;
        }
        while (!string.IsNullOrEmpty(continuation));
    }

    /// <summary>S3 returns folders (<c>CommonPrefixes</c>) and files (<c>S3Objects</c>) as two separately
    /// key-sorted lists; the contract wants one ordinal-sorted sequence, so each page is merged and
    /// re-sorted by name.</summary>
    private IEnumerable<ObjectInfo> NonRecursive(ListObjectsV2Response response, string listPrefix)
    {
        var entries = new List<ObjectInfo>();

        foreach (var commonPrefix in response.CommonPrefixes ?? [])
        {
            var path = S3Keys.ToPath(_rootPrefix, commonPrefix);
            entries.Add(new ObjectInfo(path, S3Keys.ToRef(commonPrefix), IsFolder: true, 0, null, null, null, null, null));
        }

        foreach (var s3Object in response.S3Objects ?? [])
        {
            // The folder's own marker object: it *is* this folder, not an entry inside it.
            if (string.Equals(s3Object.Key, listPrefix, StringComparison.Ordinal) || s3Object.Key.EndsWith('/'))
            {
                continue;
            }

            entries.Add(ToFileInfo(s3Object));
        }

        entries.Sort((a, b) => StringComparer.Ordinal.Compare(a.Path.Name, b.Path.Name));
        return entries;
    }

    private IEnumerable<ObjectInfo> Recursive(ListObjectsV2Response response, string listPrefix, int rootDepth, HashSet<string> seenFolders)
    {
        foreach (var s3Object in response.S3Objects ?? [])
        {
            if (string.Equals(s3Object.Key, listPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var isMarker = s3Object.Key.EndsWith('/');
            var path = S3Keys.ToPath(_rootPrefix, s3Object.Key);

            foreach (var folder in AncestorFolders(path, rootDepth, seenFolders))
            {
                yield return folder;
            }

            if (isMarker)
            {
                if (seenFolders.Add(path.Value))
                {
                    yield return new ObjectInfo(path, S3Keys.ToRef(s3Object.Key), IsFolder: true, 0, null, null, null, null, null);
                }

                continue;
            }

            yield return ToFileInfo(s3Object);
        }
    }

    /// <summary>Every folder between the listed prefix and <paramref name="path"/>, outermost first, each
    /// emitted only once per listing.</summary>
    private IEnumerable<ObjectInfo> AncestorFolders(ProviderPath path, int rootDepth, HashSet<string> seenFolders)
    {
        var segments = path.Segments;

        for (var depth = rootDepth + 1; depth < segments.Length; depth++)
        {
            var folderPath = new ProviderPath(string.Join('/', segments.Take(depth)));
            if (!seenFolders.Add(folderPath.Value))
            {
                continue;
            }

            yield return new ObjectInfo(folderPath, S3Keys.ToRef(Key(folderPath) + "/"), IsFolder: true, 0, null, null, null, null, null);
        }
    }

    private ObjectInfo ToFileInfo(S3Object s3Object)
    {
        var path = S3Keys.ToPath(_rootPrefix, s3Object.Key);
        var etag = S3UploadSession.Unquote(s3Object.ETag);
        var (providerHash, kind) = ClassifyETag(etag);

        return new ObjectInfo(
            path,
            S3Keys.ToRef(s3Object.Key),
            IsFolder: false,
            s3Object.Size ?? 0,
            ToUtc(s3Object.LastModified),
            Md5: kind == "md5" ? etag : null,
            Sha256: null,
            ProviderHash: providerHash,
            ETag: s3Object.ETag,
            ProviderHashKind: kind);
    }
}

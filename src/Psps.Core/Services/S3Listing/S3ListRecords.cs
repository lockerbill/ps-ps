using Psps.Core.Domain;

namespace Psps.Core.Services.S3Listing;

/// <summary>One page of a `ListObjects`/`ListObjectsV2` request, in index terms.
/// <paramref name="StartAfterKey"/> is already decoded — the HTTP layer resolves `continuation-token`,
/// `start-after` and v1's `marker` down to this one field. <paramref name="IncludeFolderMarkers"/> is true
/// only for `list-type=2` without a delimiter, the one case where explicit folder nodes come back as
/// zero-byte keys ending in '/' (FS §14.1).</summary>
public sealed record S3ListRequest(
    string Bucket,
    string Prefix,
    string? Delimiter,
    string? StartAfterKey,
    int MaxKeys,
    bool IncludeFolderMarkers);

/// <summary>One listed object. A folder marker has a <see cref="Key"/> ending in '/', a folder
/// <see cref="Node"/> and no <see cref="Blob"/>.</summary>
public sealed record S3ListEntry(string Key, Node Node, Blob? Blob);

/// <summary><see cref="NextStartAfterKey"/> — the last emitted key or common prefix — is set only when
/// <see cref="IsTruncated"/>; it is what the caller hands back as the next page's
/// <see cref="S3ListRequest.StartAfterKey"/> (and encodes as the continuation token).</summary>
public sealed record S3ListResult(
    IReadOnlyList<S3ListEntry> Objects,
    IReadOnlyList<string> CommonPrefixes,
    bool IsTruncated,
    string? NextStartAfterKey);

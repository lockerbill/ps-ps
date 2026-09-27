namespace Psps.Core.Abstractions.Storage;

[Flags]
public enum AdapterCapabilities
{
    None = 0,
    UnorderedParts = 1 << 0, // S3 multipart
    ServerSideMove = 1 << 1, // rename without data copy
    ServerSideCopy = 1 << 2,
    ReportsQuota = 1 << 3,
    RangeRead = 1 << 4,
    ProviderMd5 = 1 << 5,
    ProviderSha256 = 1 << 6,
    ProviderQuickXor = 1 << 7, // OneDrive
    ProviderDropboxHash = 1 << 8,
    PreservesMtime = 1 << 9,
    CaseSensitive = 1 << 10,

    /// <summary>The provider's resumable/multipart upload must declare its total size up front (OneDrive's
    /// Graph fragments and every <c>Content-Range</c> they carry). An S3 multipart upload never declares one
    /// (FS §5.5), so a partition with this flag is filtered out of placement — a skip, not a failure — for
    /// any upload whose <c>size</c> is unknown (FS §5.4 step 4a).</summary>
    RequiresUploadLength = 1 << 11,

    /// <summary>The adapter's <c>DeleteFolderIfEmptyAsync</c> cannot take content with it, whatever lands in
    /// the folder while it runs: S3 deletes one marker object and leaves the rest of the prefix alone
    /// (ADR-0018). The registry's wrapper then takes no folder lease for this adapter at all — neither the
    /// writers' shared leases nor the delete's exclusive one (ADR-0024, DS §5.2) — so a delete never waits
    /// behind a write and never holds writes back.
    ///
    /// <para>Absent (the default) means the delete is list-then-delete and may lose what lands in between:
    /// Drive, OneDrive and Dropbox delete recursively. LocalFs leaves it off too, although its non-recursive
    /// directory delete never loses content: without the lease a <c>PutAsync</c> that has created the parent
    /// directory can find it removed before it opens the file, and fail with directory-not-found.</para></summary>
    AtomicEmptyFolderDelete = 1 << 12,
}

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
}

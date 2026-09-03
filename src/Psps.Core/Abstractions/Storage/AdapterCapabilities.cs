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
}

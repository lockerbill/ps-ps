namespace Psps.Adapters.GoogleDrive;

/// <summary>The Google Drive protocol limits the adapter has to plan around (DS §7.3), as a record so
/// tests can shrink them: <paramref name="MultipartMax"/> is the largest object a single
/// <c>uploadType=multipart</c> POST carries (above it <see cref="GoogleDriveAdapter.PutAsync"/> drives the
/// resumable protocol), <paramref name="ChunkAlignment"/> the 256 KiB boundary every non-final resumable
/// chunk must be a multiple of, <paramref name="ChunkSize"/> the chunk size the adapter actually sends, and
/// <paramref name="PageSize"/> the <c>files.list</c> page size.</summary>
internal sealed record GoogleDriveLimits(long MultipartMax, long ChunkAlignment, long ChunkSize, int PageSize)
{
    /// <summary>Drive's own folder mime type: the only thing that distinguishes a folder from a file.</summary>
    public const string FolderMime = "application/vnd.google-apps.folder";

    /// <summary>What a blob is stored as when the caller declared no content type. Drive would otherwise
    /// sniff the name and can decide a <c>.csv</c> is a Google Sheet, which is not a file ps-ps could ever
    /// read back byte-for-byte (ADR-0002).</summary>
    public const string DefaultFileMime = "application/octet-stream";

    public static readonly GoogleDriveLimits Default = new(5L << 20, 256L << 10, 8L << 20, 1000);
}

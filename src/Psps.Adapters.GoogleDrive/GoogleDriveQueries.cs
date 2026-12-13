using System.Globalization;

namespace Psps.Adapters.GoogleDrive;

/// <summary>The Drive query strings and <c>fields</c> masks the adapter uses (DS §7.3), in one place so the
/// masks stay minimal. <c>fields</c> is not cosmetic on Drive: the default response for a file is dozens of
/// properties including permissions and thumbnail links, and asking for them costs latency on every single
/// listing page.</summary>
internal static class GoogleDriveQueries
{
    /// <summary>Everything the adapter needs to build an <see cref="Psps.Core.Abstractions.Storage.ObjectInfo"/>
    /// and nothing else. <c>createdTime</c> earns its place: it is how duplicates are resolved — Drive allows
    /// two files with the same name in one folder, and the oldest is the one ps-ps calls the object.</summary>
    public const string FileFields = "id,name,mimeType,size,modifiedTime,md5Checksum,sha256Checksum,createdTime";

    public const string ListFields = "nextPageToken,files(" + FileFields + ")";

    /// <summary>What an upload or a transfer needs back: the new id and the hash that fell out of the same
    /// request (ADR-0016 — a provider hash must never cost an extra round trip).</summary>
    public const string UploadFields = "id,name,size,md5Checksum,sha256Checksum,modifiedTime";

    /// <summary>Drive's query language quotes names in single quotes, with backslash escapes. A folder
    /// called <c>it's "here"</c> is perfectly legal in ps-ps, and an unescaped quote would either break the
    /// query or, worse, change what it matched.</summary>
    public static string Quote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";
    }

    public static string ChildrenOf(string parentId) =>
        $"{Quote(parentId)} in parents and trashed = false";

    public static string ChildNamed(string parentId, string name) =>
        $"{Quote(parentId)} in parents and name = {Quote(name)} and trashed = false";

    public static string ChildFolderNamed(string parentId, string name) =>
        $"{Quote(parentId)} in parents and name = {Quote(name)} and mimeType = {Quote(GoogleDriveLimits.FolderMime)} and trashed = false";

    /// <summary>Drive reports a file's size as a JSON string; the generated model already parses it, but an
    /// absent size (folders, and Google-native documents) has to mean zero rather than throw.</summary>
    public static long SizeOf(long? size) => size ?? 0;

    public static string Format(long value) => value.ToString(CultureInfo.InvariantCulture);
}

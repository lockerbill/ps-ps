using System.Globalization;
using System.Text.Json;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.OneDrive;

/// <summary>One <c>driveItem</c>, reduced to what ps-ps records about an object (DS §7.4). Graph fills
/// <see cref="QuickXorHash"/> on business and document-library drives and
/// <see cref="Sha1Hash"/>/<see cref="Sha256Hash"/> on personal ones, which is why the partition's hash kind
/// follows the drive rather than the object.</summary>
internal sealed record GraphItem(
    string Id,
    string Name,
    long Size,
    DateTimeOffset? LastModified,
    bool IsFolder,
    string? QuickXorHash,
    string? Sha1Hash,
    string? Sha256Hash,
    string? ETag);

/// <summary>The drive document (<c>GET /me/drive</c>): which drive, of what kind, and how full.</summary>
internal sealed record GraphDrive(string? Id, string? DriveType, long? Total, long? Used);

/// <summary>One reading of an asynchronous copy's monitor URL. <see cref="Status"/> is Graph's own
/// <c>inProgress</c> | <c>completed</c> | <c>failed</c> | <c>notStarted</c>.</summary>
internal sealed record GraphCopyStatus(string? Status, string? ResourceId, string? ErrorMessage);

/// <summary>Reads the handful of Microsoft Graph documents the adapter cares about. Every entry point turns
/// a malformed body into a <see cref="StorageException"/> through <see cref="OneDriveErrors"/>: a
/// <see cref="JsonException"/> escaping an adapter would break the contract (DS §5.4), and a 2xx whose body
/// is a captive portal's HTML is exactly the case that produces one.
///
/// <para>Hand-written rather than deserialised into generated models: the adapter reads nine fields out of
/// a resource that has fifty, and `$select` already narrows what Graph sends.</para></summary>
internal static class GraphJson
{
    public static GraphItem ReadItem(string? body, string operation) =>
        Read(body, operation, root => Item(root, operation));

    /// <summary>One page of a <c>children</c> listing: the items and, when Graph has more, the absolute
    /// <c>@odata.nextLink</c> that fetches the next page verbatim.</summary>
    public static (IReadOnlyList<GraphItem> Items, string? NextLink) ReadChildren(string? body, string operation) =>
        Read(body, operation, root =>
        {
            var items = new List<GraphItem>();
            if (root.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in value.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        items.Add(Item(entry, operation));
                    }
                }
            }

            return ((IReadOnlyList<GraphItem>)items, String(root, "@odata.nextLink"));
        });

    public static GraphDrive ReadDrive(string? body, string operation) =>
        Read(body, operation, root =>
        {
            long? total = null;
            long? used = null;

            if (root.TryGetProperty("quota", out var quota) && quota.ValueKind == JsonValueKind.Object)
            {
                total = Int64(quota, "total");
                used = Int64(quota, "used");
            }

            return new GraphDrive(String(root, "id"), String(root, "driveType"), total, used);
        });

    public static GraphCopyStatus ReadCopyStatus(string? body, string operation) =>
        Read(body, operation, root => new GraphCopyStatus(
            String(root, "status"),
            String(root, "resourceId"),
            String(root, "errorCode") ?? String(root, "error")));

    /// <summary>The <c>uploadUrl</c> a <c>createUploadSession</c> answers with: the pre-authenticated URL
    /// every fragment, probe, completion and cancel of that upload then goes to. It is the only thing that
    /// identifies the session, which is why it is the first thing the serialised state carries.</summary>
    public static string ReadUploadUrl(string? body, string operation) =>
        Read(body, operation, root => String(root, "uploadUrl")) is { } url && IsUploadUrl(url)
            ? url
            : throw new StorageException(OneDriveErrors.Provider, $"{operation} failed: the provider returned no usable upload URL.");

    /// <summary>Whether a value can be used as an upload URL: an absolute <c>https</c> URI, and nothing else.
    /// The URL is a pre-authenticated credential pointing at a host Graph picks, and it lives in a database
    /// row for as long as the upload does — so a tampered or downgraded one would stream the object in
    /// plaintext to somewhere of an attacker's choosing. Checked where it is first read and again where a
    /// session is rehydrated from its state.</summary>
    internal static bool IsUploadUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    /// <summary>The first byte Graph still wants, out of the <c>nextExpectedRanges</c> an upload session
    /// reports — <c>nextExpectedRanges: ["12345-"]</c>, or with an end when Graph names one. Null when the
    /// document carries no range at all, which on a fragment's answer means only "nothing to check" and on
    /// the resume probe is a failure the caller raises.</summary>
    public static long? ReadNextExpectedStart(string? body, string operation) =>
        Read(body, operation, NextExpectedStart);

    private static long? NextExpectedStart(JsonElement root)
    {
        if (!root.TryGetProperty("nextExpectedRanges", out var ranges) || ranges.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var entry in ranges.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String || entry.GetString() is not { Length: > 0 } text)
            {
                continue;
            }

            var span = text.AsSpan().Trim();
            var dash = span.IndexOf('-');
            var start = dash < 0 ? span : span[..dash];

            if (long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static T Read<T>(string? body, string operation, Func<JsonElement, T> read)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new StorageException(OneDriveErrors.Provider, $"{operation} failed: the provider returned an empty response.");
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("the provider's response was not a JSON object.");
            }

            return read(document.RootElement);
        }
        catch (JsonException ex)
        {
            throw OneDriveErrors.Map(ex, operation);
        }
    }

    private static GraphItem Item(JsonElement element, string operation)
    {
        // Both are required to be non-EMPTY, not merely present: an empty name would fail
        // ProviderPath.Combine with an ArgumentException, which is not a failure an adapter may let out
        // (DS §5.4), and an empty id would build a ProviderRef pointing at nothing.
        if (String(element, "id") is not { Length: > 0 } id)
        {
            throw new StorageException(OneDriveErrors.Provider, $"{operation} failed: the provider returned an item with no id.");
        }

        if (String(element, "name") is not { Length: > 0 } name)
        {
            throw new StorageException(OneDriveErrors.Provider, $"{operation} failed: the provider returned an item with no name.");
        }

        var isFolder = element.TryGetProperty("folder", out var folder) && folder.ValueKind == JsonValueKind.Object;

        string? quickXor = null;
        string? sha1 = null;
        string? sha256 = null;
        if (element.TryGetProperty("file", out var file) && file.ValueKind == JsonValueKind.Object
            && file.TryGetProperty("hashes", out var hashes) && hashes.ValueKind == JsonValueKind.Object)
        {
            quickXor = String(hashes, "quickXorHash");
            sha1 = String(hashes, "sha1Hash");
            sha256 = String(hashes, "sha256Hash");
        }

        // `fileSystemInfo.lastModifiedDateTime` is the time ps-ps SET on upload; `lastModifiedDateTime` is
        // when the service last touched the item. The first is the one that honours PreservesMtime.
        DateTimeOffset? modified = null;
        if (element.TryGetProperty("fileSystemInfo", out var fileSystem) && fileSystem.ValueKind == JsonValueKind.Object)
        {
            modified = Timestamp(fileSystem, "lastModifiedDateTime");
        }

        modified ??= Timestamp(element, "lastModifiedDateTime");

        return new GraphItem(
            id,
            name,
            isFolder ? 0 : Int64(element, "size") ?? 0,
            modified,
            isFolder,
            quickXor,
            sha1,
            sha256,
            String(element, "eTag"));
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>Graph reports a size as a JSON number, but a proxy or an older tenant can hand it back as a
    /// string; both are read rather than throwing over the shape of a field we can do without.</summary>
    private static long? Int64(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out var number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            _ => null,
        };
    }

    private static DateTimeOffset? Timestamp(JsonElement element, string name) =>
        String(element, name) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
}

using System.Globalization;
using System.Text.Json;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Dropbox;

/// <summary>What a Dropbox <c>Metadata</c> union is. <see cref="Deleted"/> is a tombstone a listing can
/// carry; it is never an object.</summary>
internal enum DropboxEntryKind
{
    File,
    Folder,
    Deleted,
}

/// <summary>One Dropbox metadata entry, reduced to what ps-ps records about an object (DS §7.5).
/// <see cref="ClientModified"/> is the time ps-ps SET on upload (what <c>PreservesMtime</c> promises);
/// <see cref="ServerModified"/> is when Dropbox itself last wrote the file.</summary>
internal sealed record DropboxEntry(
    DropboxEntryKind Kind,
    string? Id,
    string Name,
    string? PathDisplay,
    string? PathLower,
    long Size,
    DateTimeOffset? ClientModified,
    DateTimeOffset? ServerModified,
    string? ContentHash,
    string? Rev)
{
    public bool IsFolder => Kind == DropboxEntryKind.Folder;

    /// <summary>The lower-cased path Dropbox keys the entry by — the one spelling that is consistent across
    /// every entry of one listing, which is what a recursive listing rebuilds its tree from. Falls back to an
    /// invariant lower-casing of <c>path_display</c> when Dropbox sent none.</summary>
    public string? LowerPath => PathLower ?? PathDisplay?.ToLowerInvariant();
}

/// <summary>One page of <c>files/list_folder</c> or <c>files/list_folder/continue</c>.</summary>
internal sealed record DropboxListPage(IReadOnlyList<DropboxEntry> Entries, string? Cursor, bool HasMore);

/// <summary>Reads the handful of Dropbox documents the adapter cares about. Every entry point turns a
/// malformed body into a <see cref="StorageException"/> through <see cref="DropboxErrors"/>: a
/// <see cref="JsonException"/> escaping an adapter would break the contract (DS §5.4), and so would the
/// <see cref="ArgumentException"/> an empty name would later raise out of <c>ProviderPath.Combine</c> — so a
/// usable name and id are checked here, where the body is read.</summary>
internal static class DropboxJson
{
    /// <summary>A bare metadata document — what <c>files/get_metadata</c> and <c>files/upload</c> answer.</summary>
    public static DropboxEntry ReadMetadata(string? body, string operation) =>
        Read(body, operation, root => Entry(root, operation));

    /// <summary>The <c>{"metadata": …}</c> wrapper <c>move_v2</c>, <c>copy_v2</c>, <c>delete_v2</c> and
    /// <c>create_folder_v2</c> answer with.</summary>
    public static DropboxEntry ReadWrapped(string? body, string operation) =>
        Read(body, operation, root =>
            root.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object
                ? Entry(metadata, operation)
                : throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider's response named no metadata."));

    public static DropboxListPage ReadListPage(string? body, string operation) =>
        Read(body, operation, root =>
        {
            var entries = new List<DropboxEntry>();
            if (root.TryGetProperty("entries", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in list.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        entries.Add(Entry(entry, operation));
                    }
                }
            }

            var hasMore = root.TryGetProperty("has_more", out var more) && more.ValueKind == JsonValueKind.True;
            var cursor = String(root, "cursor");

            if (hasMore && string.IsNullOrEmpty(cursor))
            {
                throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider said there was more but named no cursor.");
            }

            return new DropboxListPage(entries, cursor, hasMore);
        });

    /// <summary><c>users/get_space_usage</c> (DS §7.5).
    ///
    /// <para>An <c>individual</c> allocation is the account's own: capacity <c>allocation.allocated</c>,
    /// usage the top-level <c>used</c>. A <c>team</c> allocation is shared, so capacity and usage are both
    /// the TEAM's (<c>allocation.allocated</c>, <c>allocation.used</c>) — comparing a team-wide capacity with
    /// one member's usage would over-state the free space by everything the rest of the team holds. A team
    /// member with a space limit of their own (<c>user_within_team_space_allocated</c> &gt; 0) is bounded by
    /// THAT and by their own usage. Any other allocation reports the usage alone.</para></summary>
    public static QuotaInfo ReadSpaceUsage(string? body, string operation) =>
        Read(body, operation, root =>
        {
            var used = Int64(root, "used");

            if (!root.TryGetProperty("allocation", out var allocation) || allocation.ValueKind != JsonValueKind.Object)
            {
                return new QuotaInfo(null, used);
            }

            switch (String(allocation, ".tag"))
            {
                case "individual":
                    return new QuotaInfo(Int64(allocation, "allocated"), used);

                case "team":
                    if (Int64(allocation, "user_within_team_space_allocated") is > 0 and var own)
                    {
                        return new QuotaInfo(own, used);
                    }

                    return new QuotaInfo(Int64(allocation, "allocated"), Int64(allocation, "used") ?? used);

                default:
                    return new QuotaInfo(null, used);
            }
        });

    private static T Read<T>(string? body, string operation, Func<JsonElement, T> read)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider returned an empty response.");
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
            throw DropboxErrors.Map(ex, operation);
        }
    }

    private static DropboxEntry Entry(JsonElement element, string operation)
    {
        var kind = String(element, ".tag") switch
        {
            "file" => DropboxEntryKind.File,
            "folder" => DropboxEntryKind.Folder,
            "deleted" => DropboxEntryKind.Deleted,
            _ => throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider returned an entry of an unknown kind."),
        };

        var pathDisplay = String(element, "path_display");
        var name = String(element, "name") is { Length: > 0 } named ? named : Leaf(pathDisplay);

        // A name must be a usable path segment: non-empty (ProviderPath.Combine would throw an
        // ArgumentException, which no adapter may let out) and without a separator (it would silently
        // address a different object).
        if (name is not { Length: > 0 } || name.Contains('/', StringComparison.Ordinal))
        {
            throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider returned an entry with no usable name.");
        }

        var id = String(element, "id");
        if (kind != DropboxEntryKind.Deleted && !DropboxRefs.IsFileId(id))
        {
            throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider returned an entry with no id.");
        }

        var size = kind == DropboxEntryKind.File ? Int64(element, "size") ?? 0 : 0;
        if (size < 0)
        {
            throw new StorageException(DropboxErrors.Provider, $"{operation} failed: the provider returned a negative size.");
        }

        return new DropboxEntry(
            kind,
            id,
            name,
            pathDisplay,
            String(element, "path_lower"),
            size,
            Timestamp(element, "client_modified"),
            Timestamp(element, "server_modified"),
            String(element, "content_hash") is { Length: > 0 } hash ? hash : null,
            String(element, "rev"));
    }

    private static string? Leaf(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var at = path.LastIndexOf('/');
        return at < 0 ? path : path[(at + 1)..];
    }

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Int64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    private static DateTimeOffset? Timestamp(JsonElement element, string name) =>
        String(element, name) is { Length: > 0 } text
        && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;
}

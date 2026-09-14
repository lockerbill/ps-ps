using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.GoogleDrive;

/// <summary>The gdrive <see cref="ProviderRef"/> JSON shape <c>{"id":"1AbC…"}</c> (DS §7.3). Drive names a
/// file by an opaque id that survives renames and moves, so — unlike S3, where the ref is the key — a
/// provider ref here says nothing about where the object lives.</summary>
internal static class GoogleDriveRefs
{
    public static ProviderRef ToRef(string fileId)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileId);
        return new ProviderRef(JsonSerializer.Serialize(new Data(fileId)));
    }

    public static string FromRef(ProviderRef @ref)
    {
        ArgumentNullException.ThrowIfNull(@ref);

        Data? data;
        try
        {
            data = JsonSerializer.Deserialize<Data>(@ref.Json);
        }
        catch (JsonException ex)
        {
            throw new StorageException(GoogleDriveErrors.Provider, "invalid provider ref.", inner: ex);
        }

        if (data is null || string.IsNullOrEmpty(data.Id))
        {
            throw new StorageException(GoogleDriveErrors.Provider, "invalid provider ref.");
        }

        return data.Id;
    }

    private sealed record Data([property: JsonPropertyName("id")] string Id);
}

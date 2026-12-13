using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.OneDrive;

/// <summary>The onedrive <see cref="ProviderRef"/> JSON shape <c>{"id":"01ABC…"}</c> (DS §7.4). Graph names
/// an item by an opaque id that survives renames and moves, and every endpoint that takes a path also takes
/// an id — so, unlike S3 where the ref IS the key, a provider ref here says nothing about where the object
/// lives, which is exactly what makes it survive a move.</summary>
internal static class OneDriveRefs
{
    public static ProviderRef ToRef(string itemId)
    {
        ArgumentException.ThrowIfNullOrEmpty(itemId);
        return new ProviderRef(JsonSerializer.Serialize(new Data(itemId)));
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
            throw new StorageException(OneDriveErrors.Provider, "invalid provider ref.", inner: ex);
        }

        if (data is null || string.IsNullOrEmpty(data.Id))
        {
            throw new StorageException(OneDriveErrors.Provider, "invalid provider ref.");
        }

        return data.Id;
    }

    private sealed record Data([property: JsonPropertyName("id")] string Id);
}

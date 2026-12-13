using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Dropbox;

/// <summary>The dropbox <see cref="ProviderRef"/> JSON shape <c>{"id":"id:AAAA…"}</c> (DS §7.5). A Dropbox
/// file id survives renames and moves, and every endpoint that takes a <c>path</c> also takes an
/// <c>id:</c> string in its place — so a ref here says nothing about where the object lives, which is
/// exactly what makes it survive a move. A path-shaped ref would break the first time something moved.
///
/// <para>Only an <c>id:</c> string is accepted back. Dropbox reads the same argument as a PATH when it
/// starts with <c>/</c>, so a tampered or foreign ref must never be able to address something the adapter
/// did not choose.</para></summary>
internal static class DropboxRefs
{
    private const string IdPrefix = "id:";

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
            throw new StorageException(DropboxErrors.Provider, "invalid provider ref.", inner: ex);
        }

        if (data?.Id is not { } id || !IsFileId(id))
        {
            throw new StorageException(DropboxErrors.Provider, "invalid provider ref.");
        }

        return id;
    }

    /// <summary>Whether a value is a Dropbox file id: <c>id:</c> and at least one character after it.</summary>
    internal static bool IsFileId(string? value) =>
        value is { Length: > 3 } && value.StartsWith(IdPrefix, StringComparison.Ordinal);

    private sealed record Data([property: JsonPropertyName("id")] string? Id);
}

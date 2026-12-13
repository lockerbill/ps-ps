using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.LocalFs;

/// <summary>Codec for the localfs <see cref="ProviderRef"/> JSON shape: <c>{"path":"a/b.txt"}</c>.</summary>
internal static class LocalFsProviderRef
{
    public static ProviderRef ToRef(ProviderPath path) =>
        new(JsonSerializer.Serialize(new Data(path.Value)));

    public static ProviderPath FromRef(ProviderRef @ref)
    {
        ArgumentNullException.ThrowIfNull(@ref);

        Data? data;
        try
        {
            data = JsonSerializer.Deserialize<Data>(@ref.Json);
        }
        catch (JsonException ex)
        {
            throw new StorageException("localfs", "invalid provider ref.", inner: ex);
        }

        if (data is null)
        {
            throw new StorageException("localfs", "invalid provider ref.");
        }

        return ProviderPath.Parse(data.Path);
    }

    private sealed record Data([property: JsonPropertyName("path")] string Path);
}

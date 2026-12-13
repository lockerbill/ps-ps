using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.S3;

/// <summary><see cref="ProviderPath"/> ⇄ object key, and the s3 <see cref="ProviderRef"/> JSON shape
/// <c>{"key":"ps-ps/a/b.txt"}</c> (DS §7.2). The root prefix always ends with '/', so the key of the
/// partition root is the prefix itself and every object key is the prefix plus the virtual path — files
/// are stored as-is, mirroring the tree (ADR-0002).</summary>
internal static class S3Keys
{
    public static string ToKey(string rootPrefix, ProviderPath path) =>
        path.IsRoot ? rootPrefix : rootPrefix + path.Value;

    /// <summary>Inverse of <see cref="ToKey"/>. A trailing '/' (a folder marker key) is trimmed by
    /// <see cref="ProviderPath.Parse"/>, so <c>ps-ps/a/</c> and <c>ps-ps/a</c> both map to <c>a</c>.</summary>
    public static ProviderPath ToPath(string rootPrefix, string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        var relative = key.StartsWith(rootPrefix, StringComparison.Ordinal) ? key[rootPrefix.Length..] : key;
        return ProviderPath.Parse(relative);
    }

    public static ProviderRef ToRef(string key) => new(JsonSerializer.Serialize(new Data(key)));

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
            throw new StorageException("s3", "invalid provider ref.", inner: ex);
        }

        if (data is null || string.IsNullOrEmpty(data.Key))
        {
            throw new StorageException("s3", "invalid provider ref.");
        }

        return data.Key;
    }

    private sealed record Data([property: JsonPropertyName("key")] string Key);
}

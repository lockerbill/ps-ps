using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.S3;

/// <summary>Parsed shape of an s3 partition's <c>config_json</c> (DS §7.2):
/// <c>{ "endpoint": "...", "region"?: "us-east-1", "bucket": "...", "accessKeyId": "...",
/// "secretAccessKey": "...", "forcePathStyle"?: true, "capacityBytes": n, "storageClass"?: "STANDARD" }</c>.
///
/// <para>Nothing here ever reaches a log or an exception message: <see cref="AccessKeyId"/> and
/// <see cref="SecretAccessKey"/> are the partition's secret fields, so parse failures name the field, never
/// its value.</para></summary>
internal sealed record S3Config(
    string Endpoint,
    string Region,
    string Bucket,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle,
    long CapacityBytes,
    string? StorageClass)
{
    public const string DefaultRegion = "us-east-1";

    private const string Provider = "s3";

    public static S3Config Parse(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        var endpoint = RequiredString(config, "endpoint");
        var region = OptionalString(config, "region") ?? DefaultRegion;
        var bucket = RequiredString(config, "bucket");
        var accessKeyId = RequiredString(config, "accessKeyId");
        var secretAccessKey = RequiredString(config, "secretAccessKey");
        var forcePathStyle = OptionalBool(config, "forcePathStyle") ?? true;
        var capacityBytes = RequiredLong(config, "capacityBytes");
        var storageClass = OptionalString(config, "storageClass");

        return new S3Config(endpoint, region, bucket, accessKeyId, secretAccessKey, forcePathStyle, capacityBytes, storageClass);
    }

    private static string RequiredString(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null || node.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException(Provider, $"config '{name}' is required and must be a string.");
        }

        return node.GetValue<string>();
    }

    private static string? OptionalString(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException(Provider, $"config '{name}' must be a string.");
        }

        return node.GetValue<string>();
    }

    private static bool? OptionalBool(JsonObject config, string name)
    {
        if (!config.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new StorageException(Provider, $"config '{name}' must be a boolean.");
        }

        return node.GetValue<bool>();
    }

    private static long RequiredLong(JsonObject config, string name)
    {
        if (TryReadInteger(config, name, out var value))
        {
            return value;
        }

        throw new StorageException(Provider, $"config '{name}' is required and must be an integer.");
    }

    /// <summary>Reads an integer field whatever CLR type it was built from: <see cref="JsonValue"/>'s
    /// <c>TryGetValue&lt;T&gt;</c> only succeeds for the exact type the value was created with unless it is
    /// JsonElement-backed, so an <c>int</c> written by a caller and a <c>long</c> parsed from JSON both have
    /// to be probed (the same dance <c>ConfigSchema</c> does).</summary>
    internal static bool TryReadInteger(JsonObject config, string name, out long result)
    {
        result = 0;

        if (!config.TryGetPropertyValue(name, out var node) || node is not JsonValue value || node.GetValueKind() != JsonValueKind.Number)
        {
            return false;
        }

        if (value.TryGetValue<long>(out var asLong))
        {
            result = asLong;
            return true;
        }

        if (value.TryGetValue<int>(out var asInt))
        {
            result = asInt;
            return true;
        }

        if (value.TryGetValue<double>(out var asDouble) && asDouble == Math.Floor(asDouble))
        {
            result = (long)asDouble;
            return true;
        }

        return false;
    }
}

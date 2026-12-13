using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.LocalFs;

/// <summary>Parsed shape of a localfs partition's <c>config_json</c> (DS §7.1): <c>{ "path": "...",
/// "capacityBytes"?: n, "usedBytesCacheSeconds"?: n }</c>.</summary>
internal sealed record LocalFsConfig(string Path, long? CapacityBytes, int UsedBytesCacheSeconds)
{
    /// <summary>Default TTL of the used-bytes cache: walking the whole tree on every quota/health call is
    /// O(files), and quota is read on every placement decision.</summary>
    public const int DefaultUsedBytesCacheSeconds = 60;

    public static LocalFsConfig Parse(JsonObject config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (!config.TryGetPropertyValue("path", out var pathNode) ||
            pathNode is null ||
            pathNode.GetValueKind() != JsonValueKind.String)
        {
            throw new StorageException("localfs", "config 'path' is required and must be a string.");
        }

        var path = pathNode.GetValue<string>();
        long? capacityBytes = null;

        if (config.TryGetPropertyValue("capacityBytes", out var capacityNode) && capacityNode is not null)
        {
            try
            {
                capacityBytes = capacityNode.GetValue<long>();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                throw new StorageException("localfs", "config 'capacityBytes' must be an integer.", inner: ex);
            }
        }

        var usedBytesCacheSeconds = DefaultUsedBytesCacheSeconds;
        if (config.TryGetPropertyValue("usedBytesCacheSeconds", out var cacheNode) && cacheNode is not null)
        {
            try
            {
                usedBytesCacheSeconds = cacheNode.GetValue<int>();
            }
            catch (Exception ex) when (ex is InvalidOperationException or FormatException)
            {
                throw new StorageException("localfs", "config 'usedBytesCacheSeconds' must be an integer.", inner: ex);
            }

            if (usedBytesCacheSeconds < 0)
            {
                throw new StorageException("localfs", "config 'usedBytesCacheSeconds' must not be negative.");
            }
        }

        return new LocalFsConfig(path, capacityBytes, usedBytesCacheSeconds);
    }
}

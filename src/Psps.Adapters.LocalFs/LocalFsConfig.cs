using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.LocalFs;

/// <summary>Parsed shape of a localfs partition's <c>config_json</c> (DS §7.1): <c>{ "path": "...",
/// "capacityBytes"?: n }</c>.</summary>
internal sealed record LocalFsConfig(string Path, long? CapacityBytes)
{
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

        return new LocalFsConfig(path, capacityBytes);
    }
}

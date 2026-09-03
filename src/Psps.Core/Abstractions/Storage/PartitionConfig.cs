using System.Text.Json.Nodes;

namespace Psps.Core.Abstractions.Storage;

/// <summary>Adapter-facing partition config; <see cref="Config"/> has already been decrypted.</summary>
public sealed record PartitionConfig(string PartitionId, string Name, string Root, JsonObject Config);

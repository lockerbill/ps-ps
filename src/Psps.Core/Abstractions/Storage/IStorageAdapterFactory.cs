using System.Text.Json.Nodes;

namespace Psps.Core.Abstractions.Storage;

public interface IStorageAdapterFactory
{
    /// <summary>"gdrive" | "s3" | "onedrive" | "dropbox" | "localfs".</summary>
    string ProviderKind { get; }

    /// <summary>Validates a partition's config_json.</summary>
    ConfigSchema ConfigSchema { get; }

    /// <summary>Optional OAuth support; null for s3/localfs.</summary>
    IOAuthFlow? OAuth { get; }

    Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct);

    /// <summary>Provider-specific checks that <see cref="ConfigSchema"/> — which only knows field names,
    /// types and requiredness — cannot express, e.g. "this path must be absolute". Returns the problems;
    /// empty means acceptable. Run by <c>PartitionService.AddAsync</c> before an adapter is ever built, so a
    /// bad config is a 400 <c>Validation</c> naming the field rather than a 502 from a failed pre-flight.
    /// The default accepts anything the schema accepted.</summary>
    IReadOnlyList<string> ValidateConfig(JsonObject config) => [];
}

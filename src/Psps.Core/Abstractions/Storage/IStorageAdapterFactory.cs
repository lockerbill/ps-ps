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
}

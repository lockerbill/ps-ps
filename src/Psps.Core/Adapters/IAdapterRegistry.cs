using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;

namespace Psps.Core.Adapters;

/// <summary>Builds and caches <see cref="IStorageAdapter"/> instances per partition, decrypting the partition's
/// secret config fields on the way (DS §5, §9.1).</summary>
public interface IAdapterRegistry
{
    IReadOnlyDictionary<string, IStorageAdapterFactory> Factories { get; }

    /// <summary>Cached per partition id + <c>UpdatedAt</c>; a config change yields a fresh adapter.</summary>
    Task<IStorageAdapter> GetAsync(Partition partition, CancellationToken ct);

    /// <summary>Disposes and removes any cached instance for this partition id.</summary>
    Task InvalidateAsync(string partitionId);
}

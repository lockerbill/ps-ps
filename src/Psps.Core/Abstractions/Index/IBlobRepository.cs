using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IBlobRepository
{
    Task<Blob?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Blob blob, CancellationToken ct);

    Task UpdateAsync(Blob blob, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>M3 uses this for dedup; implemented now. Joins a live canonical node on an active|readonly partition.</summary>
    Task<Blob?> FindLiveAsync(string sha256, long size, CancellationToken ct);
}

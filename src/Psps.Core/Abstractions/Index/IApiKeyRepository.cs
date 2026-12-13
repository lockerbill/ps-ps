using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IApiKeyRepository
{
    Task<ApiKey?> GetByPrefixAsync(string prefix, CancellationToken ct);

    Task<ApiKey?> GetByIdAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<ApiKey>> GetAllAsync(CancellationToken ct);

    Task AddAsync(ApiKey key, CancellationToken ct);

    Task UpdateAsync(ApiKey key, CancellationToken ct);
}

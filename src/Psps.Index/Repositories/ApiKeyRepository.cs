using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class ApiKeyRepository(PspsDbContext db) : IApiKeyRepository
{
    public async Task<ApiKey?> GetByPrefixAsync(string prefix, CancellationToken ct) =>
        await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Prefix == prefix, ct).ConfigureAwait(false);

    public async Task<ApiKey?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.ApiKeys.AsNoTracking().FirstOrDefaultAsync(k => k.Id == id, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<ApiKey>> GetAllAsync(CancellationToken ct) =>
        await db.ApiKeys.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    public async Task AddAsync(ApiKey key, CancellationToken ct)
    {
        db.ApiKeys.Add(key);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(ApiKey key, CancellationToken ct)
    {
        db.ApiKeys.Update(key);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }
}

using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class S3CredentialRepository(PspsDbContext db) : IS3CredentialRepository
{
    public async Task<S3Credential?> GetByAccessKeyIdAsync(string accessKeyId, CancellationToken ct) =>
        await db.S3Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.AccessKeyId == accessKeyId, ct).ConfigureAwait(false);

    public async Task<S3Credential?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.S3Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<S3Credential>> GetAllAsync(CancellationToken ct) =>
        await db.S3Credentials.AsNoTracking().OrderBy(c => c.CreatedAt).ToListAsync(ct).ConfigureAwait(false);

    public async Task AddAsync(S3Credential credential, CancellationToken ct)
    {
        db.S3Credentials.Add(credential);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(S3Credential credential, CancellationToken ct)
    {
        db.S3Credentials.Update(credential);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }
}

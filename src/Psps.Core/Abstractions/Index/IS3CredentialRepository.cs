using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IS3CredentialRepository
{
    Task<S3Credential?> GetByAccessKeyIdAsync(string accessKeyId, CancellationToken ct);

    Task<S3Credential?> GetByIdAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<S3Credential>> GetAllAsync(CancellationToken ct);

    Task AddAsync(S3Credential credential, CancellationToken ct);

    Task UpdateAsync(S3Credential credential, CancellationToken ct);
}

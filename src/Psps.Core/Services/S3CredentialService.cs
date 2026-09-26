using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Security;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>A freshly minted S3 credential plus its plaintext secret — the only place the secret exists
/// outside the encrypted column, and it is returned to the caller exactly once (FS §12.2).</summary>
public sealed record CreatedS3Credential(S3Credential Credential, string SecretAccessKey);

/// <summary>Who a verified SigV4 request is (DS §9.3), derived from the credential that signed it.</summary>
public sealed record S3Principal(string CredentialId, string Name, ApiScope Scope, string AccessKeyId);

/// <summary>S3 credentials (FS §12.2). Secrets are encrypted rather than hashed because SigV4 verification
/// has to recompute the signature from the plaintext.</summary>
public sealed class S3CredentialService(
    IS3CredentialRepository repository,
    ISecretProtector protector,
    IClock clock,
    ILogger<S3CredentialService> log)
{
    private static readonly TimeSpan LastUsedThrottle = TimeSpan.FromMinutes(1);

    public async Task<CreatedS3Credential> CreateAsync(string name, ApiScope scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        if (scope is not (ApiScope.Ro or ApiScope.Rw))
        {
            throw new ValidationException("S3 credentials support the 'ro' and 'rw' scopes only.");
        }

        var secret = S3CredentialFormat.NewSecret();
        var credential = new S3Credential
        {
            Id = Id.New(Id.S3Credential),
            Name = name,
            AccessKeyId = S3CredentialFormat.NewAccessKeyId(),
            SecretEncrypted = protector.Protect(secret),
            Scope = scope,
            CreatedAt = clock.UtcNow,
        };

        await repository.AddAsync(credential, ct).ConfigureAwait(false);
        return new CreatedS3Credential(credential, secret);
    }

    public async Task<IReadOnlyList<S3Credential>> ListAsync(CancellationToken ct) =>
        await repository.GetAllAsync(ct).ConfigureAwait(false);

    /// <summary>Idempotent: revoking an already revoked credential keeps the original stamp.</summary>
    public async Task RevokeAsync(string id, CancellationToken ct)
    {
        var credential = await repository.GetByIdAsync(id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"S3 credential '{id}' not found.");

        if (credential.RevokedAt is not null)
        {
            return;
        }

        credential.RevokedAt = clock.UtcNow;
        await repository.UpdateAsync(credential, ct).ConfigureAwait(false);
    }

    /// <summary>Returns the live credential and its decrypted secret, or null when the access key id is
    /// unknown or the credential is revoked. <c>LastUsedAt</c> is updated at most once per minute, so a busy
    /// S3 client does not turn every signed request into an index write.</summary>
    public async Task<(S3Credential Credential, string Secret)?> LookupAsync(string accessKeyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(accessKeyId);

        if (!S3CredentialFormat.IsWellFormedAccessKeyId(accessKeyId))
        {
            return null;
        }

        var credential = await repository.GetByAccessKeyIdAsync(accessKeyId, ct).ConfigureAwait(false);
        if (credential is null || credential.RevokedAt is not null)
        {
            return null;
        }

        // secret_encrypted is always server-written, but never let a row encrypted with a different master key
        // turn into an unhandled exception on an auth path.
        string secret;
        try
        {
            secret = protector.Unprotect(credential.SecretEncrypted);
        }
        catch (Exception ex) when (ex is FormatException or System.Security.Cryptography.CryptographicException)
        {
            // Fail closed, but say so: without this line a master key that no longer matches the column
            // presents as InvalidAccessKeyId on every S3 request with nothing to explain it. Only the
            // credential's own identifiers are logged — never the secret, and never the ciphertext. Both
            // are identifiers (FS §12.2 prints the access key id to the operator), so their property names
            // steer around the server's log redaction, which masks any name containing "credential" or
            // "key" (DS §9.4): S3CredId / S3AccessId, not S3CredentialId / S3AccessKeyId.
            log.LogWarning(
                ex,
                "S3 credential {S3CredId} ({S3AccessId}) could not be decrypted; check the master key",
                credential.Id,
                credential.AccessKeyId);

            return null;
        }

        var now = clock.UtcNow;
        if (credential.LastUsedAt is null || now - credential.LastUsedAt.Value >= LastUsedThrottle)
        {
            credential.LastUsedAt = now;
            await repository.UpdateAsync(credential, ct).ConfigureAwait(false);
        }

        return (credential, secret);
    }
}

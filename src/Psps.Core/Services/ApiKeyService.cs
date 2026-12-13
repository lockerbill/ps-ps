using System.Security.Cryptography;
using System.Text;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Security;
using Psps.Core.Time;

namespace Psps.Core.Services;

public sealed class ApiKeyService(IApiKeyRepository repository, IClock clock)
{
    private static readonly TimeSpan LastUsedThrottle = TimeSpan.FromMinutes(1);

    public async Task<CreatedApiKey> CreateAsync(string name, ApiScope scope, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var (token, prefix, hash) = ApiKeyFormat.Create();
        var key = new ApiKey
        {
            Id = Id.New(Id.ApiKey),
            Name = name,
            Prefix = prefix,
            Hash = hash,
            Scope = scope,
            CreatedAt = clock.UtcNow,
        };

        await repository.AddAsync(key, ct).ConfigureAwait(false);
        return new CreatedApiKey(key, token);
    }

    public async Task<IReadOnlyList<ApiKey>> ListAsync(CancellationToken ct) =>
        await repository.GetAllAsync(ct).ConfigureAwait(false);

    public async Task RevokeAsync(string id, CancellationToken ct)
    {
        var key = await repository.GetByIdAsync(id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"API key '{id}' not found.");

        key.RevokedAt = clock.UtcNow;
        await repository.UpdateAsync(key, ct).ConfigureAwait(false);
    }

    /// <summary>Prefix lookup + constant-time hash comparison; revoked keys never authenticate.
    /// <c>LastUsedAt</c> is updated at most once per minute to avoid a write on every request.</summary>
    public async Task<ApiKey?> AuthenticateAsync(string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(token);

        if (!ApiKeyFormat.TryParse(token, out var prefix))
        {
            return null;
        }

        var key = await repository.GetByPrefixAsync(prefix, ct).ConfigureAwait(false);
        if (key is null || key.RevokedAt is not null)
        {
            return null;
        }

        // key.Hash is always server-generated (SHA-256 hex), but never let a corrupt row turn into an
        // unhandled FormatException on an auth path.
        byte[] expectedHash;
        try
        {
            expectedHash = Convert.FromHexString(key.Hash);
        }
        catch (FormatException)
        {
            return null;
        }

        var actualHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        if (expectedHash.Length != actualHash.Length || !CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
        {
            return null;
        }

        var now = clock.UtcNow;
        if (key.LastUsedAt is null || now - key.LastUsedAt.Value >= LastUsedThrottle)
        {
            key.LastUsedAt = now;
            await repository.UpdateAsync(key, ct).ConfigureAwait(false);
        }

        return key;
    }
}

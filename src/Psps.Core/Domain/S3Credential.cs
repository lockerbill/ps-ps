namespace Psps.Core.Domain;

/// <summary>DS §3.2 "s3_credentials" entity (FS §12.2). Plain class used directly as an EF entity by
/// Psps.Index. Unlike an <see cref="ApiKey"/> the secret is stored <em>encrypted</em>, not hashed: SigV4
/// verification needs the plaintext to recompute the signature.</summary>
public sealed class S3Credential
{
    public required string Id { get; set; }

    public required string Name { get; set; }

    /// <summary>"PSPS" + 16 uppercase alphanumerics, unique across live and revoked rows.</summary>
    public required string AccessKeyId { get; set; }

    /// <summary>The 40-char secret access key, protected with <c>ISecretProtector</c> (DS §9.1).</summary>
    public required string SecretEncrypted { get; set; }

    /// <summary><see cref="ApiScope.Ro"/> or <see cref="ApiScope.Rw"/>; <see cref="ApiScope.Admin"/> is not
    /// available to S3 credentials (FS §12.2).</summary>
    public ApiScope Scope { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}

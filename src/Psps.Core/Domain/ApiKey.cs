namespace Psps.Core.Domain;

/// <summary>DS §3.2 "api_keys" entity. Plain class used directly as an EF entity by Psps.Index.</summary>
public sealed class ApiKey
{
    public required string Id { get; set; }

    public required string Name { get; set; }

    /// <summary>8-char lookup prefix, indexed.</summary>
    public required string Prefix { get; set; }

    /// <summary>SHA-256 of the full key, hex.</summary>
    public required string Hash { get; set; }

    public ApiScope Scope { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }
}

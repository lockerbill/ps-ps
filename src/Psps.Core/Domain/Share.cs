namespace Psps.Core.Domain;

/// <summary>DS §3.2 "shares" entity. Plain class used directly as an EF entity by Psps.Index.
///
/// <para>The token itself is never stored: <see cref="TokenHash"/> is its SHA-256 (hex), and the plaintext
/// is returned exactly once, by the create call (DS §8.5, §9.1). <see cref="ShareState"/> is computed from
/// this row and its node, never persisted.</para></summary>
public sealed class Share
{
    public required string Id { get; set; }

    /// <summary>SHA-256 of the share token, hex. Unique.</summary>
    public required string TokenHash { get; set; }

    /// <summary>The shared file's node. Cascades: a purged node takes its dangling shares with it.</summary>
    public required string NodeId { get; set; }

    /// <summary>Exclusive: the share is already gone at this instant.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Null = unlimited.</summary>
    public int? MaxDownloads { get; set; }

    public int Downloads { get; set; }

    /// <summary>Argon2id PHC string, or null when the share is not password-protected.</summary>
    public string? PasswordHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? RevokedAt { get; set; }

    public DateTimeOffset? LastAccessAt { get; set; }
}

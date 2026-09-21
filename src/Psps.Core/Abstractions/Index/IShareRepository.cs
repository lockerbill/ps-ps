using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IShareRepository
{
    Task AddAsync(Share share, CancellationToken ct);

    Task<Share?> GetByIdAsync(string id, CancellationToken ct);

    /// <summary>Lookup by the SHA-256 (hex) of the token — the only way the public route finds a share.</summary>
    Task<Share?> GetByTokenHashAsync(string tokenHash, CancellationToken ct);

    /// <summary>Newest first (<c>id</c> descending — ULIDs sort by creation time). Cursor is
    /// base64url(id) of the last item on the previous page.</summary>
    Task<Page<Share>> ListAsync(string? cursor, int limit, CancellationToken ct);

    /// <summary>Touches <c>revoked_at</c> alone — a targeted write, not a whole-row one, so it cannot clobber
    /// a download counted concurrently. The download counter is never written this way (see
    /// <see cref="TryConsumeDownloadAsync"/>).</summary>
    Task UpdateAsync(Share share, CancellationToken ct);

    /// <summary>Counts one download, in ONE conditional statement:
    /// <c>UPDATE shares SET downloads = downloads + 1, last_access_at = @now WHERE id = @id AND
    /// revoked_at IS NULL AND expires_at &gt; @now AND (max_downloads IS NULL OR downloads &lt; max_downloads)</c>.
    ///
    /// <para>False means the row did not qualify — revoked, expired, or exhausted by a download that
    /// committed concurrently — and the caller must not stream a body (FS §10). Reading the counter and
    /// writing it back would let two simultaneous downloads share the last permit.</para></summary>
    Task<bool> TryConsumeDownloadAsync(string id, DateTimeOffset now, CancellationToken ct);
}

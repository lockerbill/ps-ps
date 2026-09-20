using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;

namespace Psps.Core.Tests.Fakes;

/// <summary>M9 additions: the <c>shares</c> table. The one member that is more than a dictionary lookup is
/// <see cref="IShareRepository.TryConsumeDownloadAsync"/>, which applies the real repository's WHERE clause
/// and its increment under a lock, so a test that runs two downloads concurrently sees the same
/// one-permit-one-winner behaviour SQLite gives.</summary>
public sealed partial class InMemoryIndex : IShareRepository
{
    private readonly Dictionary<string, Share> _shares = new(StringComparer.Ordinal);

    /// <summary>Guards <see cref="_shares"/> for the conditional download counter alone; every other member
    /// of the fake is single-threaded, as the services under test are.</summary>
    private readonly Lock _sharesGate = new();

    public IReadOnlyDictionary<string, Share> Shares => _shares;

    Task IShareRepository.AddAsync(Share share, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(share);

        lock (_sharesGate)
        {
            if (_shares.ContainsKey(share.Id))
            {
                throw new AlreadyExistsException($"Share '{share.Id}' already exists.");
            }

            if (_shares.Values.Any(s => string.Equals(s.TokenHash, share.TokenHash, StringComparison.Ordinal)))
            {
                throw new AlreadyExistsException("A share with this token already exists.");
            }

            if (!_nodes.ContainsKey(share.NodeId))
            {
                throw new InvalidOperationException(
                    $"FK violation: share '{share.Id}' references missing node '{share.NodeId}' (shares.node_id -> nodes.id).");
            }

            _shares[share.Id] = CopyOf(share);
        }

        return Task.CompletedTask;
    }

    Task<Share?> IShareRepository.GetByIdAsync(string id, CancellationToken ct)
    {
        lock (_sharesGate)
        {
            return Task.FromResult(_shares.TryGetValue(id, out var share) ? CopyOf(share) : null);
        }
    }

    Task<Share?> IShareRepository.GetByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        lock (_sharesGate)
        {
            var share = _shares.Values.FirstOrDefault(s => string.Equals(s.TokenHash, tokenHash, StringComparison.Ordinal));
            return Task.FromResult(share is null ? null : CopyOf(share));
        }
    }

    Task<Page<Share>> IShareRepository.ListAsync(string? cursor, int limit, CancellationToken ct)
    {
        lock (_sharesGate)
        {
            var ordered = _shares.Values.OrderByDescending(s => s.Id, StringComparer.Ordinal).ToList();

            var startIndex = 0;
            if (!string.IsNullOrEmpty(cursor))
            {
                var lastId = DecodeCursor(cursor);
                var lastIndex = ordered.FindIndex(s => string.Equals(s.Id, lastId, StringComparison.Ordinal));
                startIndex = lastIndex < 0 ? ordered.Count : lastIndex + 1;
            }

            var page = ordered.Skip(startIndex).Take(limit).Select(CopyOf).ToList();
            var nextCursor = startIndex + page.Count < ordered.Count ? EncodeCursor(page[^1].Id) : null;
            return Task.FromResult(new Page<Share>(page, nextCursor));
        }
    }

    Task IShareRepository.UpdateAsync(Share share, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(share);

        lock (_sharesGate)
        {
            _shares[share.Id] = CopyOf(share);
        }

        return Task.CompletedTask;
    }

    Task<bool> IShareRepository.TryConsumeDownloadAsync(string id, DateTimeOffset now, CancellationToken ct)
    {
        lock (_sharesGate)
        {
            if (!_shares.TryGetValue(id, out var share) ||
                share.RevokedAt is not null ||
                share.ExpiresAt <= now ||
                (share.MaxDownloads is { } max && share.Downloads >= max))
            {
                return Task.FromResult(false);
            }

            share.Downloads++;
            share.LastAccessAt = now;
            return Task.FromResult(true);
        }
    }

    /// <summary>The <c>shares.node_id</c> cascade: unlike the RESTRICT FKs that guard user data (it is one of
    /// the schema's three cascades, with <c>upload_parts.upload_id</c> and
    /// <c>index_snapshots.partition_id</c>), a deleted node does not refuse to go because shares point at
    /// it — it takes them with it.</summary>
    private void CascadeSharesOf(string nodeId)
    {
        lock (_sharesGate)
        {
            foreach (var id in _shares.Values
                         .Where(s => string.Equals(s.NodeId, nodeId, StringComparison.Ordinal))
                         .Select(s => s.Id)
                         .ToList())
            {
                _shares.Remove(id);
            }
        }
    }

    private static Share CopyOf(Share share) => new()
    {
        Id = share.Id,
        TokenHash = share.TokenHash,
        NodeId = share.NodeId,
        ExpiresAt = share.ExpiresAt,
        MaxDownloads = share.MaxDownloads,
        Downloads = share.Downloads,
        PasswordHash = share.PasswordHash,
        CreatedAt = share.CreatedAt,
        RevokedAt = share.RevokedAt,
        LastAccessAt = share.LastAccessAt,
    };
}

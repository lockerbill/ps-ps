using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Security;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Share links (FS §10, DS §8.5): one public, unauthenticated URL that streams one file.
///
/// <para>A share points at a NODE, not a path, so renaming or moving the file keeps the link working and
/// trashing it takes the link down until the file is restored.</para>
///
/// <para><b>Every way a share can be gone reads the same.</b> Revoked, expired, exhausted, dangling and
/// never-existed all answer <see cref="NotFoundException"/> with the message <c>share not found</c>, and the
/// lockout is checked BEFORE the state is — so someone hammering a password cannot use the answers to learn
/// whether the share is still alive (FS §10).</para></summary>
public sealed class ShareService(
    IShareRepository shares,
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IPasswordHasher hasher,
    ShareLockout lockout,
    IClock clock,
    ILogger<ShareService> log)
{
    private const string GoneMessage = "share not found";

    /// <summary>Creates a share over the live file at <paramref name="request"/>'s path. The token is
    /// returned once, here, and stored only as its SHA-256.</summary>
    public async Task<CreatedShare> CreateAsync(CreateShareRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var now = clock.UtcNow;

        // The request is judged before anything is looked up: a malformed one should not cost a query.
        if (request.ExpiresAt <= now)
        {
            throw new ValidationException("A share must expire in the future.");
        }

        if (request.MaxDownloads is { } max && max < 1)
        {
            throw new ValidationException("maxDownloads must be at least 1.");
        }

        if (request.Password is { Length: 0 })
        {
            throw new ValidationException("A share password must not be empty.");
        }

        var node = await nodes.GetLiveByPathAsync(request.Path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{request.Path}' does not exist.");

        if (node.Kind != NodeKind.File)
        {
            throw new ValidationException("only files can be shared");
        }

        var (token, tokenHash) = ShareToken.Create();
        var share = new Share
        {
            Id = Id.New(Id.Share),
            TokenHash = tokenHash,
            NodeId = node.Id,
            ExpiresAt = request.ExpiresAt,
            MaxDownloads = request.MaxDownloads,
            Downloads = 0,
            PasswordHash = request.Password is null ? null : hasher.Hash(request.Password),
            CreatedAt = now,
        };

        await shares.AddAsync(share, ct).ConfigureAwait(false);

        // The id, never the token and never the path: this line ends up in a file somebody else can read.
        log.LogInformation(
            "Created share {ShareId} for node {NodeId}, expires {ExpiresAt:o}", share.Id, node.Id, share.ExpiresAt);

        return new CreatedShare(share, token);
    }

    public async Task<Page<ShareInfo>> ListAsync(string? cursor, int limit, CancellationToken ct)
    {
        var page = await shares.ListAsync(cursor, limit, ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        // One batch lookup for the whole page's nodes, not one GetByIdAsync per share (an N+1 that scaled
        // with the page size).
        var nodeIds = page.Items.Select(s => s.NodeId).Distinct(StringComparer.Ordinal).ToList();
        var found = await nodes.GetByIdsAsync(nodeIds, ct).ConfigureAwait(false);
        var byId = found.ToDictionary(n => n.Id, StringComparer.Ordinal);

        var items = page.Items
            .Select(share =>
            {
                var node = byId.GetValueOrDefault(share.NodeId);
                return new ShareInfo(share, node, StateOf(share, node, now));
            })
            .ToList();

        return new Page<ShareInfo>(items, page.NextCursor);
    }

    public async Task<ShareInfo> GetAsync(string id, CancellationToken ct)
    {
        var share = await shares.GetByIdAsync(id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Share '{id}' not found.");

        return await ToInfoAsync(share, clock.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>Revokes a share, idempotently: a second call leaves the original <c>revoked_at</c> alone, so
    /// the record of when the link stopped working does not drift with retries. Index-only — M9 adds no
    /// provider delete, and the file itself is untouched.</summary>
    public async Task<ShareInfo> RevokeAsync(string id, CancellationToken ct)
    {
        var share = await shares.GetByIdAsync(id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Share '{id}' not found.");

        if (share.RevokedAt is null)
        {
            share.RevokedAt = clock.UtcNow;
            await shares.UpdateAsync(share, ct).ConfigureAwait(false);
            log.LogInformation("Revoked share {ShareId}", share.Id);
        }

        return await ToInfoAsync(share, clock.UtcNow, ct).ConfigureAwait(false);
    }

    /// <summary>Turns a token from a <c>/s/{token}</c> request into everything needed to stream the file, or
    /// throws. The order of the checks is deliberate (see the type's remarks):
    ///
    /// <list type="number">
    /// <item>shape, then lookup — a garbage path never costs a query;</item>
    /// <item>the lockout, BEFORE the state, so a locked-out guesser learns nothing about the share;</item>
    /// <item>the state — every non-active reason answers identically;</item>
    /// <item>the password;</item>
    /// <item>the blob and partition, through the one helper <see cref="DownloadService"/> itself uses.</item>
    /// </list></summary>
    public async Task<ShareAccess> ResolveAsync(string token, string? password, CancellationToken ct)
    {
        if (!ShareToken.LooksValid(token))
        {
            throw new NotFoundException(GoneMessage);
        }

        var share = await shares.GetByTokenHashAsync(ShareToken.HashOf(token), ct).ConfigureAwait(false)
            ?? throw new NotFoundException(GoneMessage);

        if (lockout.IsLocked(share.Id, out var remaining))
        {
            throw new RateLimitedException("too many failed password attempts", remaining);
        }

        // StateOf answers Dangling for a null node, so the explicit check is only here to tell the compiler
        // what the state machine already guarantees: Active means a live file.
        var file = await nodes.GetByIdAsync(share.NodeId, ct).ConfigureAwait(false);
        if (file is null || StateOf(share, file, clock.UtcNow) != ShareState.Active)
        {
            throw new NotFoundException(GoneMessage);
        }

        if (share.PasswordHash is { } passwordHash)
        {
            if (password is null)
            {
                throw new UnauthorizedException("password required");
            }

            if (!hasher.Verify(password, passwordHash))
            {
                lockout.RecordFailure(share.Id);
                if (lockout.IsLocked(share.Id, out var locked))
                {
                    log.LogWarning(
                        "Share {ShareId} locked for {LockMinutes} minutes after {Failures} failed password attempts",
                        share.Id,
                        (int)locked.TotalMinutes,
                        ShareLockout.MaxFailures);
                }

                throw new UnauthorizedException("password required");
            }

            lockout.Reset(share.Id);
        }

        if (file.BlobId is null)
        {
            // A live file node holding no blob is an index inconsistency, not a fact about this share. The
            // helper below would describe it — and name the user's path — to an anonymous caller, so this one
            // branch is answered with the same "gone" as every other dead end.
            throw new NotFoundException(GoneMessage);
        }

        return new ShareAccess(share, await DownloadService
            .ResolveContentAsync(file, blobs, partitions, ct)
            .ConfigureAwait(false));
    }

    /// <summary>Counts one download, immediately before a body is streamed (FS §10). One conditional
    /// statement decides it, so two requests racing for the last permit cannot both win; false means the
    /// caller must answer 404 instead of sending bytes.
    ///
    /// <para>On success <paramref name="share"/> is brought in line with the row, so the caller does not have
    /// to re-read it to report the new count.</para></summary>
    public async Task<bool> TryConsumeAsync(Share share, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(share);

        var now = clock.UtcNow;
        if (!await shares.TryConsumeDownloadAsync(share.Id, now, ct).ConfigureAwait(false))
        {
            return false;
        }

        share.Downloads++;
        share.LastAccessAt = now;
        return true;
    }

    /// <summary>Computed, never stored. Precedence is <c>Revoked &gt; Expired &gt; Exhausted &gt; Dangling
    /// &gt; Active</c>: a revoked share reads as revoked whatever else is also true of it.
    ///
    /// <para>Expiry is EXCLUSIVE, matching the repository's <c>expires_at &gt; now</c> — a share whose expiry
    /// is exactly <paramref name="now"/> is already gone, so no share can read Active and then be refused its
    /// body by the counter.</para></summary>
    public static ShareState StateOf(Share share, Node? node, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(share);

        if (share.RevokedAt is not null)
        {
            return ShareState.Revoked;
        }

        if (share.ExpiresAt <= now)
        {
            return ShareState.Expired;
        }

        if (share.MaxDownloads is { } max && share.Downloads >= max)
        {
            return ShareState.Exhausted;
        }

        if (node is null || node.State != NodeState.Live || node.Kind != NodeKind.File)
        {
            return ShareState.Dangling;
        }

        return ShareState.Active;
    }

    private async Task<ShareInfo> ToInfoAsync(Share share, DateTimeOffset now, CancellationToken ct)
    {
        var node = await nodes.GetByIdAsync(share.NodeId, ct).ConfigureAwait(false);
        return new ShareInfo(share, node, StateOf(share, node, now));
    }
}

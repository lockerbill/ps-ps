using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>One OAuth flow waiting for its callback (DS §7.3). <see cref="PartialConfig"/> carries the
/// client credentials an <c>add</c> supplied on the command line so the exchange can resolve the same client
/// the consent URL was built for; a reauth leaves it null and re-reads the partition instead.
/// <see cref="FlowState"/> is the value <see cref="IOAuthFlow.Start"/> returned as
/// <see cref="OAuthStart.FlowState"/> — the PKCE code verifier for a public client (ADR-0022), null otherwise
/// — attached after the flow starts and handed back to <see cref="IOAuthFlow.ExchangeCodeAsync"/> unchanged.
/// It never leaves this store.</summary>
public sealed record PendingOAuth(
    string State,
    string ProviderKind,
    string RedirectUri,
    string? PartitionId,
    JsonObject? PartialConfig,
    DateTimeOffset ExpiresAt,
    string? FlowState = null);

/// <summary>The pending OAuth flows, keyed by <c>state</c>. In memory and process-local on purpose: ps-ps is
/// one process (ADR-0004), a flow lives for minutes, and a restart mid-flow is a flow the user simply runs
/// again — persisting it would put a client secret in the index for no gain.
///
/// <para>A state is single use and expires after <see cref="Ttl"/>: <see cref="Take"/> removes what it
/// returns, so a replayed callback finds nothing.</para></summary>
public sealed class OAuthStateStore(IClock clock)
{
    /// <summary>How long a consent URL stays usable. Long enough to sign in and pick an account, short
    /// enough that an abandoned flow cannot be resumed later from a browser history entry.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, PendingOAuth> _pending = new(StringComparer.Ordinal);

    /// <summary>Registers a flow and returns it, with a freshly generated 43-character base64url state
    /// (32 random bytes). Expired entries are dropped on the way, so an abandoned flow cannot accumulate.</summary>
    public PendingOAuth Create(string providerKind, string redirectUri, string? partitionId, JsonObject? partialConfig)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerKind);
        ArgumentException.ThrowIfNullOrEmpty(redirectUri);

        var now = clock.UtcNow;
        PruneExpired(now);

        var pending = new PendingOAuth(NewState(), providerKind, redirectUri, partitionId, partialConfig, now + Ttl);
        _pending[pending.State] = pending;
        return pending;
    }

    /// <summary>Consumes <paramref name="state"/>: the pending flow, or null when it is unknown, already
    /// used or expired. An expired entry is removed rather than left to be found again.</summary>
    public PendingOAuth? Take(string state)
    {
        if (string.IsNullOrEmpty(state) || !_pending.TryRemove(state, out var pending))
        {
            return null;
        }

        return pending.ExpiresAt <= clock.UtcNow ? null : pending;
    }

    /// <summary>Attaches the value <see cref="IOAuthFlow.Start"/> returned as <see cref="OAuthStart.FlowState"/>
    /// to the pending flow it belongs to, once the flow has started (the state has to exist first, since it is
    /// what <see cref="IOAuthFlow.Start"/> is called with). A no-op when <paramref name="state"/> is no longer
    /// pending — the flow it was for has already been abandoned or raced away by a callback.</summary>
    public void AttachFlowState(string state, string? flowState)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);

        if (_pending.TryGetValue(state, out var pending))
        {
            _pending.TryUpdate(state, pending with { FlowState = flowState }, pending);
        }
    }

    private static string NewState() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private void PruneExpired(DateTimeOffset now)
    {
        foreach (var (state, pending) in _pending)
        {
            if (pending.ExpiresAt <= now)
            {
                _pending.TryRemove(state, out _);
            }
        }
    }
}

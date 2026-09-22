namespace Psps.Core.Abstractions.Storage;

/// <summary>The provider consent URL to send the user to, and the single-use <c>state</c> that ties the
/// callback back to the pending flow (DS §7.3). <paramref name="FlowState"/> is opaque to Core — for a public
/// OAuth client (ADR-0022) it is the PKCE code verifier, null for a flow that needs none (Drive). It is kept
/// with the pending flow in <see cref="Psps.Core.Services.OAuthStateStore"/> and MUST NEVER leave the server:
/// <c>PartitionService.BeginOAuthAsync</c>/<c>BeginReauthAsync</c> return this record with the field cleared,
/// and the REST DTO has no property for it at all.</summary>
public sealed record OAuthStart(string AuthorizationUrl, string State, string? FlowState = null);

/// <summary>What exchanging an authorisation code yields: the long-lived refresh token (stored encrypted in
/// the partition's config) and, when the provider says so, the account the grant belongs to.</summary>
public sealed record OAuthResult(string RefreshToken, string? AccountEmail);

/// <summary>The OAuth client the flow runs as — the user's own registered application, resolved from the
/// partition config first and the server-wide <c>providers.&lt;kind&gt;.*</c> settings second.
/// <paramref name="ClientSecret"/> is null for a public client (OneDrive, Dropbox: ADR-0022) that registers no
/// secret with a desktop application at all. The secret, when there is one, is held in memory only for the
/// length of one flow and is never logged or returned by the API.
///
/// <para><paramref name="Tenant"/> is null for every provider but OneDrive, whose authority is per-partition
/// (single-tenant registrations, or a personal-only <c>consumers</c> authority) rather than fixed the way
/// Drive's and Dropbox's are. It travels the same two-source path as the client id: the partition config
/// first (on reauth), the caller-supplied partial config second (on add, before a partition exists at all —
/// see <c>PartitionOAuthEndpoints.PartialConfig</c>). A flow that has no notion of a tenant ignores it, the
/// same way <see cref="IOAuthFlow.ExchangeCodeAsync"/>'s <c>flowState</c> is ignored by a confidential
/// client.</para></summary>
public sealed record OAuthClientCredentials(string ClientId, string? ClientSecret, string? Tenant = null);

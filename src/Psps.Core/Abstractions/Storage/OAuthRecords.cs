namespace Psps.Core.Abstractions.Storage;

/// <summary>The provider consent URL to send the user to, and the single-use <c>state</c> that ties the
/// callback back to the pending flow (DS §7.3).</summary>
public sealed record OAuthStart(string AuthorizationUrl, string State);

/// <summary>What exchanging an authorisation code yields: the long-lived refresh token (stored encrypted in
/// the partition's config) and, when the provider says so, the account the grant belongs to.</summary>
public sealed record OAuthResult(string RefreshToken, string? AccountEmail);

/// <summary>The OAuth client the flow runs as — the user's own registered application, resolved from the
/// partition config first and the server-wide <c>providers.&lt;kind&gt;.*</c> settings second. The secret is
/// held in memory only for the length of one flow and is never logged or returned by the API.</summary>
public sealed record OAuthClientCredentials(string ClientId, string ClientSecret);

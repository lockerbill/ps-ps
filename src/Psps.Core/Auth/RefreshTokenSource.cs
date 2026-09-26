using System.Text.Json;
using System.Text.Json.Serialization;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Time;

namespace Psps.Core.Auth;

/// <summary>Turns a long-lived OAuth refresh token into short-lived access tokens (RFC 6749 §6). Both new M10
/// adapters (OneDrive, Dropbox) speak a bare Bearer-token API rather than wrapping a client library the way
/// Drive's does, so this is the one piece of the refresh dance every adapter would otherwise duplicate — and
/// it belongs in Core, not an adapter, because it is <c>HttpClient</c> and <c>System.Text.Json</c> and
/// nothing else: no provider SDK, no ASP.NET, no EF Core.
///
/// <para>An access token is cached until <see cref="PreExpiry"/> before its <c>expires_in</c>, and every
/// caller past the first during a refresh waits on the same one (<see cref="SemaphoreSlim"/>) rather than
/// mint a second token nobody asked for. A refusal is handed to the caller's own error mapper
/// (<paramref name="map"/> in the constructor) so each adapter's mapper does the same scrubbing it does for
/// every other provider failure — this class has no opinion on what is retryable or permanent, only on
/// <em>when</em> to ask the token endpoint again.</para>
///
/// <para>A rotated <c>refresh_token</c> in a response replaces the one held here for later refreshes, and is
/// handed to <paramref name="onRotated"/> — which is how the partition's encrypted config learns it (DS §9.1,
/// ADR-0026). The callback runs inside the same single-flight section as the refresh that produced the token,
/// so two rotations are delivered strictly in order and a slow write of an older one can never land after a
/// newer one. It is a write-back, not part of the refresh: whatever it throws is swallowed here (the
/// delegate's owner logs its own failure), because the provider has already issued the token and failing the
/// call that asked for it would turn an index hiccup into a provider outage.</para></summary>
public sealed class RefreshTokenSource(
    HttpClient httpClient,
    Uri tokenEndpoint,
    string clientId,
    string? clientSecret,
    string refreshToken,
    IReadOnlyDictionary<string, string>? extraParameters,
    Func<Exception, string, StorageException> map,
    IClock clock,
    Func<string, CancellationToken, Task>? onRotated = null) : IDisposable
{
    /// <summary>How long before the cached access token's own <c>expires_in</c> a call must mint a fresh one
    /// instead of handing out one that could expire mid-request.</summary>
    private static readonly TimeSpan PreExpiry = TimeSpan.FromSeconds(60);

    private readonly SemaphoreSlim _gate = new(1, 1);

    private string _refreshToken = refreshToken;
    private string? _accessToken;
    private DateTimeOffset _expiresAt = DateTimeOffset.MinValue;

    /// <summary>The current access token, refreshing it first when there is none cached or the cached one is
    /// within <see cref="PreExpiry"/> of expiring. Concurrent callers during a refresh share the one request
    /// in flight rather than each minting their own.</summary>
    public async ValueTask<string> GetAccessTokenAsync(CancellationToken ct)
    {
        if (TryGetCached(out var cached))
        {
            return cached;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return TryGetCached(out cached) ? cached : await RefreshAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forces the next <see cref="GetAccessTokenAsync"/> to mint a fresh token — for a provider that
    /// answers 401 on a token this source still considers valid.</summary>
    public void Invalidate()
    {
        _accessToken = null;
        _expiresAt = DateTimeOffset.MinValue;
    }

    public void Dispose() => _gate.Dispose();

    private bool TryGetCached(out string token)
    {
        if (_accessToken is { } cached && clock.UtcNow + PreExpiry < _expiresAt)
        {
            token = cached;
            return true;
        }

        token = "";
        return false;
    }

    private async Task<string> RefreshAsync(CancellationToken ct)
    {
        var fields = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = _refreshToken,
            ["client_id"] = clientId,
        };

        if (clientSecret is { Length: > 0 })
        {
            fields["client_secret"] = clientSecret;
        }

        if (extraParameters is not null)
        {
            foreach (var (key, value) in extraParameters)
            {
                fields[key] = value;
            }
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, tokenEndpoint)
        {
            Content = new FormUrlEncodedContent(fields),
        };

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw map(ex, "refresh the access token");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw map(OAuthExchangeErrors.ParseRefusal(response.StatusCode, body), "refresh the access token");
            }

            TokenResponse? token;
            try
            {
                token = JsonSerializer.Deserialize<TokenResponse>(body);
            }
            catch (JsonException ex)
            {
                throw map(ex, "refresh the access token");
            }

            if (token?.AccessToken is not { Length: > 0 } accessToken)
            {
                throw map(new FormatException("the token response carried no access_token"), "refresh the access token");
            }

            _accessToken = accessToken;
            _expiresAt = clock.UtcNow + TimeSpan.FromSeconds(Math.Max(0, token.ExpiresIn));

            // Held in memory first, so the next refresh spends the new token whatever the write-back does:
            // a provider that rotates (Entra, on every refresh) may already have retired the old one.
            if (token.RefreshToken is { Length: > 0 } rotated && !string.Equals(rotated, _refreshToken, StringComparison.Ordinal))
            {
                _refreshToken = rotated;
                await NotifyRotatedAsync(rotated).ConfigureAwait(false);
            }

            return accessToken;
        }
    }

    /// <summary>Hands a rotated token to <paramref name="onRotated"/>, still inside the single-flight section.
    /// With <see cref="CancellationToken.None"/>, deliberately: the provider has already spent the old token,
    /// so a caller that gives up now must not also abandon the one write that keeps the stored copy alive.
    /// Any failure is swallowed (see the class summary) — the delegate's owner is the one that logs it.</summary>
    private async Task NotifyRotatedAsync(string rotated)
    {
        if (onRotated is null)
        {
            return;
        }

        try
        {
            await onRotated(rotated, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Backstop only: the owner's delegate catches and logs its own failure (partition id, never the
            // value). Nothing is logged here — this class has no logger, and the token must not reach one.
        }
    }

    private sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken);
}

/// <summary>What a token endpoint's error body carries (RFC 6749 §5.2), before an adapter's own mapper turns
/// it into a <see cref="StorageException"/>. <see cref="ErrorCode"/> is what a mapper checks for
/// <c>invalid_grant</c> — a revoked or expired refresh token, curable only by re-running the OAuth flow — to
/// mark the resulting <see cref="StorageAuthException"/> permanent the same way <c>GoogleDriveErrors</c> does
/// for Drive's own token refusals.</summary>
public sealed class RefreshTokenRefusedException(string? errorCode, string? errorDescription, int statusCode)
    : Exception(errorDescription is { Length: > 0 } ? errorDescription : errorCode ?? "the token endpoint refused the refresh_token grant.")
{
    public string? ErrorCode { get; } = errorCode;

    public int StatusCode { get; } = statusCode;
}

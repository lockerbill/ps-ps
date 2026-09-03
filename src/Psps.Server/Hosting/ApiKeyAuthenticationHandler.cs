using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Psps.Core.Services;

namespace Psps.Server.Hosting;

/// <summary>Authentication scheme "ApiKey" (contracts.md "Auth"): <c>Authorization: Bearer psps_…</c> →
/// <see cref="ApiKeyService.AuthenticateAsync"/>. No/malformed header → <see cref="AuthenticateResult.NoResult"/>
/// (anonymous, so <c>/healthz</c> etc. stay reachable); a well-formed but invalid/revoked key →
/// <see cref="AuthenticateResult.Fail(string)"/>.</summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    ApiKeyService apiKeyService)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    private const string BearerPrefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(HeaderNames.Authorization, out var header) || header.Count == 0)
        {
            return AuthenticateResult.NoResult();
        }

        var value = header[0];
        if (value is null || !value.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var token = value[BearerPrefix.Length..];
        if (token.Length == 0)
        {
            return AuthenticateResult.NoResult();
        }

        var key = await apiKeyService.AuthenticateAsync(token, Context.RequestAborted).ConfigureAwait(false);
        if (key is null)
        {
            return AuthenticateResult.Fail("invalid API key");
        }

        var claims = new[]
        {
            new Claim(PspsClaimTypes.Sub, key.Id),
            new Claim(PspsClaimTypes.Name, key.Name),
            new Claim(PspsClaimTypes.Scope, ScopeText.ToText(key.Scope)),
            new Claim(PspsClaimTypes.Prefix, key.Prefix),
        };
        var identity = new ClaimsIdentity(claims, SchemeName);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return AuthenticateResult.Success(ticket);
    }
}

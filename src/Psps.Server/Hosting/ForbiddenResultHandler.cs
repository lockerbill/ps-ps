using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Psps.Server.Api.Json;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>Writes the FS §15 error envelope for authentication/authorization failures instead of the
/// framework's default empty 401/403 body: 401 <c>Unauthorized</c> "missing or invalid API key" when the
/// caller isn't authenticated at all, 403 <c>Forbidden</c> "scope X required" when authenticated but the
/// policy's minimum scope wasn't met.</summary>
public sealed class ForbiddenResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authorizeResult);

        if (authorizeResult.Succeeded)
        {
            await _default.HandleAsync(next, context, policy, authorizeResult).ConfigureAwait(false);
            return;
        }

        var authenticated = context.User.Identity?.IsAuthenticated == true;
        var status = authenticated ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
        var code = authenticated ? "Forbidden" : "Unauthorized";
        var message = authenticated ? ForbiddenMessage(policy) : "missing or invalid API key";

        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json; charset=utf-8";
        context.Response.Headers[RequestIdMiddleware.HeaderName] = context.TraceIdentifier;

        var body = new ErrorEnvelopeJson(new ErrorBodyJson(code, message, null, context.TraceIdentifier));
        await context.Response.WriteAsJsonAsync(body, PspsJsonOptions.Web, context.RequestAborted).ConfigureAwait(false);
    }

    private static string ForbiddenMessage(AuthorizationPolicy policy)
    {
        foreach (var requirement in policy.Requirements)
        {
            if (requirement is ScopeRequirement scopeRequirement)
            {
                return $"scope {ScopeText.ToText(scopeRequirement.MinimumScope)} required";
            }
        }

        return "insufficient scope";
    }
}

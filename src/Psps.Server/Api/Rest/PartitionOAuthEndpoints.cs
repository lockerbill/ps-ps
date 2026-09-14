using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary>The two OAuth routes of FS §13 — <c>POST /v1/partitions/oauth/start</c> and
/// <c>POST /v1/partitions/{id}/reauth</c> (+ <c>/complete</c>) — plus the shared rule for what an OAuth
/// failure looks like on the wire. All admin, like every other partition mutation.
///
/// <para>An add's own callback half lives on the existing <c>POST /v1/partitions</c> route (a body with an
/// <c>oauth</c> block), so a client has one way to create a partition whatever the provider.</para></summary>
public static class PartitionOAuthEndpoints
{
    public static IEndpointRouteBuilder MapPartitionOAuthEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/partitions").WithTags("partitions");

        group.MapPost("/oauth/start", StartAsync)
            .RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("StartPartitionOAuth");
        group.MapPost("/{id}/reauth", ReauthAsync)
            .RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("StartPartitionReauth");
        group.MapPost("/{id}/reauth/complete", ReauthCompleteAsync)
            .RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("CompletePartitionReauth");

        return app;
    }

    /// <summary>An OAuth exchange that the provider refuses is the CLIENT's problem, not a provider outage:
    /// the user declined consent, the code was already used, the clock is wrong, the redirect does not match
    /// the registered one. So it is a 400 <c>Validation</c> rather than the 502 a bare
    /// <see cref="StorageAuthException"/> would otherwise map to (FS §15) — and deliberately without the
    /// provider's own text, which can carry the client id back out.</summary>
    internal static async Task<T> MapAuthFailureAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (StorageAuthException)
        {
            throw new ValidationException("authorisation failed: the provider refused the authorisation code.");
        }
    }

    private static async Task<IResult> StartAsync(
        OAuthStartRequest? body,
        PartitionService partitionService,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Provider) || string.IsNullOrEmpty(body.RedirectUri))
        {
            throw new ValidationException("'provider' and 'redirectUri' are required.");
        }

        var start = await partitionService
            .BeginOAuthAsync(body.Provider, body.RedirectUri, PartialConfig(body), ct)
            .ConfigureAwait(false);

        return Results.Ok(new OAuthStartJson(start.State, start.AuthorizationUrl));
    }

    private static async Task<IResult> ReauthAsync(
        string id,
        ReauthStartRequest? body,
        PartitionService partitionService,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.RedirectUri))
        {
            throw new ValidationException("'redirectUri' is required.");
        }

        var start = await partitionService.BeginReauthAsync(id, body.RedirectUri, ct).ConfigureAwait(false);
        return Results.Ok(new OAuthStartJson(start.State, start.AuthorizationUrl));
    }

    private static async Task<IResult> ReauthCompleteAsync(
        string id,
        OAuthCompleteRequest? body,
        PartitionService partitionService,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.State) || string.IsNullOrEmpty(body.Code))
        {
            throw new ValidationException("'state' and 'code' are required.");
        }

        var partition = await MapAuthFailureAsync(() =>
            partitionService.CompleteReauthAsync(id, body.State, body.Code, ct)).ConfigureAwait(false);

        return Results.Ok(PartitionJson.From(partition, partitionService.Redact(partition)));
    }

    /// <summary>The client credentials the caller supplied, as the config fragment the flow is started with.
    /// Null when neither is present, which is the "use the server-wide client" case.</summary>
    private static JsonObject? PartialConfig(OAuthStartRequest body)
    {
        var config = new JsonObject();

        if (!string.IsNullOrEmpty(body.ClientId))
        {
            config["clientId"] = body.ClientId;
        }

        if (!string.IsNullOrEmpty(body.ClientSecret))
        {
            config["clientSecret"] = body.ClientSecret;
        }

        return config.Count == 0 ? null : config;
    }
}

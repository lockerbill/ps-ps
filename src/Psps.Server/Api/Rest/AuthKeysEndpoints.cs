using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

public static class AuthKeysEndpoints
{
    public static IEndpointRouteBuilder MapAuthKeysEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/auth/keys").WithTags("auth");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.Admin).WithName("ListApiKeys");
        group.MapPost("/", CreateAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("CreateApiKey");
        group.MapDelete("/{id}", DeleteAsync).RequireAuthorization(ScopePolicies.Admin).WithName("RevokeApiKey");

        return app;
    }

    private static async Task<IResult> ListAsync(ApiKeyService apiKeyService, CancellationToken ct)
    {
        var keys = await apiKeyService.ListAsync(ct).ConfigureAwait(false);
        return Results.Ok(keys.Select(ToJson).ToList());
    }

    private static async Task<IResult> CreateAsync(ApiKeyCreateRequest? body, ApiKeyService apiKeyService, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Name) || string.IsNullOrEmpty(body.Scope))
        {
            throw new ValidationException("'name' and 'scope' are required.");
        }

        if (!ScopeText.TryParse(body.Scope, out var scope))
        {
            throw new ValidationException($"'{body.Scope}' is not a valid scope (expected ro, rw or admin).");
        }

        var created = await apiKeyService.CreateAsync(body.Name, scope, ct).ConfigureAwait(false);
        var json = ToJson(created.Key) with { Token = created.Token };
        return Results.Json(json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> DeleteAsync(string id, ApiKeyService apiKeyService, CancellationToken ct)
    {
        await apiKeyService.RevokeAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static ApiKeyJson ToJson(ApiKey key) =>
        new(key.Id, key.Name, key.Prefix, ScopeText.ToText(key.Scope), key.CreatedAt, key.LastUsedAt, key.RevokedAt);
}

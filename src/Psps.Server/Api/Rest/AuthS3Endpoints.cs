using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>/v1/auth/s3</c> (FS §12.2): admin-only CRUD over the S3 credentials the S3 surface signs
/// with. The secret access key is returned by <c>POST</c> only; list responses never carry it.</summary>
public static class AuthS3Endpoints
{
    public static IEndpointRouteBuilder MapAuthS3Endpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/auth/s3").WithTags("auth");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.Admin).WithName("ListS3Credentials");
        group.MapPost("/", CreateAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("CreateS3Credential");
        group.MapDelete("/{id}", DeleteAsync).RequireAuthorization(ScopePolicies.Admin).WithName("RevokeS3Credential");

        return app;
    }

    private static async Task<IResult> ListAsync(S3CredentialService credentials, CancellationToken ct)
    {
        var rows = await credentials.ListAsync(ct).ConfigureAwait(false);
        return Results.Ok(rows.Select(ToJson).ToList());
    }

    private static async Task<IResult> CreateAsync(S3CredentialCreateRequest? body, S3CredentialService credentials, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Name) || string.IsNullOrEmpty(body.Scope))
        {
            throw new ValidationException("'name' and 'scope' are required.");
        }

        if (!ScopeText.TryParse(body.Scope, out var scope))
        {
            throw new ValidationException($"'{body.Scope}' is not a valid scope (expected ro or rw).");
        }

        var created = await credentials.CreateAsync(body.Name, scope, ct).ConfigureAwait(false);
        var json = ToJson(created.Credential) with { SecretAccessKey = created.SecretAccessKey };
        return Results.Json(json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> DeleteAsync(string id, S3CredentialService credentials, CancellationToken ct)
    {
        await credentials.RevokeAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static S3CredentialJson ToJson(S3Credential credential) =>
        new(credential.Id, credential.Name, credential.AccessKeyId, ScopeText.ToText(credential.Scope),
            credential.CreatedAt, credential.LastUsedAt, credential.RevokedAt);
}

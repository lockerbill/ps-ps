using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Psps.Server.OpenApi;

/// <summary>Document-level shaping for the generated <c>v1</c> OpenAPI document (DS §10.1, task-9-brief.md):
/// a <c>servers</c> entry of <c>/</c> (the document is served relative to whatever host it is fetched from,
/// never a baked-in origin), <c>info.version</c> pinned to the literal <c>"v1"</c> (never the build's
/// informational version, so the committed <c>docs/openapi/v1.json</c> changes only when the API itself
/// does), and the one security scheme <see cref="BearerSecurityRequirementTransformer"/> references by id.
///
/// <para>Also sorts <see cref="Microsoft.OpenApi.OpenApiDocument.Tags"/> by name. <c>AddOpenApi</c> collects
/// them into a hash-based set as it walks the registered endpoints; enumerating that set is what decides the
/// order the <c>"tags"</c> JSON array comes out in, and nothing about a hash-based set's enumeration order is
/// guaranteed to repeat between two runs of the same process — the one place the generated document was
/// observed to vary run over run. Sorting here, once, is cheaper than trying to make the drift test tolerant
/// of an array whose order does not mean anything.</para></summary>
public sealed class PspsOpenApiDocumentTransformer : IOpenApiDocumentTransformer
{
    public const string BearerSchemeId = "bearer";

    public Task TransformAsync(OpenApiDocument document, OpenApiDocumentTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(document);

        // Title defaults to the hosting entry assembly's name, which is "psps" from a real `psps serve` but
        // "Psps.Server.Tests" from this document's own drift test — pin it so the committed document (and
        // what a real server serves) never depends on which process happened to generate it.
        document.Info.Title = "ps-ps";
        document.Info.Version = "v1";
        document.Servers = [new OpenApiServer { Url = "/" }];

        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>(StringComparer.Ordinal);
        document.Components.SecuritySchemes[BearerSchemeId] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "bearer",
            Description = "A ps-ps API key (FS §12.1), sent as `Authorization: Bearer psps_...`.",
        };

        if (document.Tags is { Count: > 1 })
        {
            document.Tags = document.Tags.OrderBy(tag => tag.Name, StringComparer.Ordinal).ToHashSet();
        }

        return Task.CompletedTask;
    }
}

/// <summary>Adds the bearer security requirement to every operation whose endpoint does not carry
/// <see cref="IAllowAnonymous"/> metadata (task-9-brief.md step 1: "every <c>/v1</c> operation carries the
/// bearer security requirement... if the executor finds an <c>AllowAnonymous</c> <c>/v1</c> route, the fact
/// follows the endpoint metadata, not this sentence"). This is exactly the same metadata
/// <c>UseAuthorization</c> itself reads, so an operation's declared security here can never drift from what
/// the running server actually enforces on it — the public share route (<c>GET|HEAD /s/{token}</c>,
/// <see cref="Psps.Server.Api.Rest.SharePublicEndpoints"/>) and the two health routes are the only ones
/// currently marked anonymous; the S3 catch-all carries no metadata at all here because it is
/// <c>ExcludeFromDescription</c>d and never reaches this transformer.</summary>
public sealed class BearerSecurityRequirementTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(context);

        var metadata = context.Description.ActionDescriptor.EndpointMetadata;
        var allowsAnonymous = metadata.Any(static m => m is IAllowAnonymous);

        if (!allowsAnonymous)
        {
            operation.Security = new List<OpenApiSecurityRequirement>
            {
                new()
                {
                    [new OpenApiSecuritySchemeReference(PspsOpenApiDocumentTransformer.BearerSchemeId, context.Document)] = new List<string>(),
                },
            };
        }

        return Task.CompletedTask;
    }
}

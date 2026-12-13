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
/// observed to vary run over run. The replacement is a <see cref="SortedSet{T}"/> rather than a fresh
/// <see cref="HashSet{T}"/> built from a sorted sequence: <c>document.Tags</c>'s declared type is
/// <c>ISet&lt;OpenApiTag&gt;</c>, which a <c>SortedSet&lt;OpenApiTag&gt;</c> satisfies just as well, and its
/// enumeration order (an in-order tree walk under <see cref="TagNameComparer"/>) is a documented contract of
/// the type, not an incidental detail of how one particular <c>HashSet&lt;T&gt;</c> implementation happens to
/// lay out its entries array. Two distinct tags with one name throw <see cref="InvalidOperationException"/>
/// rather than being merged by that comparer (M12.8).</para></summary>
public sealed class PspsOpenApiDocumentTransformer : IOpenApiDocumentTransformer
{
    public const string BearerSchemeId = "bearer";

    /// <summary><see cref="OpenApiTag"/> has no natural ordering of its own, so <see cref="SortedSet{T}"/>
    /// needs this to sort by <see cref="OpenApiTag.Name"/>.</summary>
    private sealed class TagNameComparer : IComparer<OpenApiTag>
    {
        public static readonly TagNameComparer Instance = new();

        public int Compare(OpenApiTag? x, OpenApiTag? y) => string.CompareOrdinal(x?.Name, y?.Name);
    }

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
            // M12.8: the sorted set calls two tags with one name equal and silently keeps only the first, so
            // two distinct tags sharing a name (one described, one not) would lose one without a trace.
            var duplicate = document.Tags
                .GroupBy(static t => t.Name, StringComparer.Ordinal)
                .FirstOrDefault(static g => g.Count() > 1);
            if (duplicate is not null)
            {
                throw new InvalidOperationException(
                    $"The OpenAPI document has {duplicate.Count()} distinct tags named '{duplicate.Key}'; give them one definition.");
            }

            document.Tags = new SortedSet<OpenApiTag>(document.Tags, TagNameComparer.Instance);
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

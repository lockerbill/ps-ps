using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

public static class FoldersEndpoints
{
    public static IEndpointRouteBuilder MapFoldersEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapPost("/v1/folders", CreateAsync)
            .RequireAuthorization(ScopePolicies.ReadWrite)
            .WithJsonBodySizeLimit()
            .WithName("CreateFolder")
            .WithTags("folders");

        return app;
    }

    /// <summary>mkdir -p, idempotent (FS §3.3): 201 when the folder didn't already exist, 200 when it did.</summary>
    private static async Task<IResult> CreateAsync(FolderCreateRequest? body, NamespaceService namespaceService, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Path))
        {
            throw new ValidationException("path is required");
        }

        var path = VirtualPath.Parse(body.Path);

        var existedAsFolder = await AlreadyExistsAsFolderAsync(namespaceService, path, ct).ConfigureAwait(false);
        var node = await namespaceService.EnsureFolderAsync(path, ct).ConfigureAwait(false);
        var json = NodeJson.From(new NodeInfo(node, null, null));

        return existedAsFolder
            ? Results.Ok(json)
            : Results.Json(json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<bool> AlreadyExistsAsFolderAsync(NamespaceService namespaceService, VirtualPath path, CancellationToken ct)
    {
        try
        {
            var info = await namespaceService.StatAsync(path, ct).ConfigureAwait(false);
            return info.Node.Kind == NodeKind.Folder;
        }
        catch (NotFoundException)
        {
            return false;
        }
    }
}

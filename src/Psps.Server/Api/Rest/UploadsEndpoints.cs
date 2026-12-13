using System.Globalization;
using System.Security.Claims;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary>Resumable uploads (FS §6.2, §13): begin a session, PUT its parts in order, complete or abort it.
/// Every route is <c>rw</c>; a session additionally belongs to the API key that began it, so another key sees
/// 404 rather than being told the session exists (admin sees everything).
///
/// <para>Part bodies are streamed straight into <see cref="UploadSessionService.WritePartAsync"/> — exactly
/// like <c>PUT /v1/files/content</c>, and for the same reason: a part is up to <c>upload.partSize</c> bytes
/// and must never be buffered by the HTTP layer. Only the small JSON bodies carry a size limit.</para></summary>
public static class UploadsEndpoints
{
    public static IEndpointRouteBuilder MapUploadsEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/uploads").WithTags("uploads");

        group.MapPost("/", BeginAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("BeginUpload");
        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("ListUploads");
        group.MapGet("/{id}", GetAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("GetUpload");
        group.MapPut("/{id}/parts/{partNumber:int}", WritePartAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("UploadPart");
        group.MapPost("/{id}/complete", CompleteAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("CompleteUpload");
        group.MapDelete("/{id}", AbortAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("AbortUpload");

        return app;
    }

    private static async Task<IResult> BeginAsync(HttpContext http, UploadBeginRequest? body, UploadSessionService sessions, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Path))
        {
            throw new ValidationException("path is required");
        }

        var request = new BeginUploadRequest(
            VirtualPath.Parse(body.Path),
            body.Size,
            body.Sha256,
            body.ContentType,
            ParseMtime(body.Mtime),
            body.Partition,
            body.Overwrite ?? false,
            RequireKeyId(http.User),
            Kind: "rest");

        var status = await sessions.BeginAsync(request, ct).ConfigureAwait(false);
        return Results.Json(
            new UploadBeginJson(status.UploadId, status.PartSize, status.NextPart, status.ExpiresAt),
            statusCode: StatusCodes.Status201Created);
    }

    /// <summary>The caller's own sessions; <c>?all=true</c> (admin only) lists every session on the server.</summary>
    private static async Task<IResult> ListAsync(HttpContext http, bool? all, UploadSessionService sessions, CancellationToken ct)
    {
        if (all == true && !ScopeGuards.HasAdminScope(http.User))
        {
            return ScopeGuards.Forbidden(http, "admin");
        }

        var items = all == true
            ? await sessions.ListAllAsync(ct).ConfigureAwait(false)
            : await sessions.ListForKeyAsync(RequireKeyId(http.User), ct).ConfigureAwait(false);

        return Results.Ok(new UploadListJson([.. items.Select(ToJson)]));
    }

    private static async Task<IResult> GetAsync(HttpContext http, string id, UploadSessionService sessions, CancellationToken ct)
    {
        await EnsureOwnedAsync(http, sessions, id, ct).ConfigureAwait(false);
        var status = await sessions.GetAsync(id, ct).ConfigureAwait(false);
        return Results.Ok(ToJson(status));
    }

    private static async Task<IResult> WritePartAsync(
        HttpContext http,
        string id,
        int partNumber,
        UploadSessionService sessions,
        CancellationToken ct)
    {
        if (http.Request.ContentLength is not { } length)
        {
            throw new LengthRequiredException("Content-Length is required.");
        }

        await EnsureOwnedAsync(http, sessions, id, ct).ConfigureAwait(false);

        var outcome = await sessions.WritePartAsync(id, partNumber, http.Request.Body, length, ct).ConfigureAwait(false);
        return Results.Ok(new UploadPartJson(outcome.PartNumber, outcome.NextPart, outcome.BytesReceived, outcome.Buffered));
    }

    /// <summary>Finishes the session and commits the object (DS §6.1 steps 7-10). Same 201/200 split and same
    /// headers as <c>PUT /v1/files/content</c>, so a client can treat both uploads identically.</summary>
    private static async Task<IResult> CompleteAsync(
        HttpContext http,
        string id,
        UploadCompleteRequest? body,
        UploadSessionService sessions,
        CancellationToken ct)
    {
        await EnsureOwnedAsync(http, sessions, id, ct).ConfigureAwait(false);

        var outcome = await sessions.CompleteAsync(id, string.IsNullOrEmpty(body?.Sha256) ? null : body.Sha256, ct).ConfigureAwait(false);

        var nodeInfo = outcome.Node;
        if (nodeInfo.Blob is not null)
        {
            http.Response.Headers.ETag = nodeInfo.Blob.ETag;
            http.Response.Headers["X-Psps-Sha256"] = nodeInfo.Blob.Sha256;
        }

        if (nodeInfo.Partition is not null)
        {
            http.Response.Headers["X-Psps-Partition"] = nodeInfo.Partition.Name;
        }

        var json = NodeJson.From(nodeInfo);
        return outcome.Created
            ? Results.Json(json, statusCode: StatusCodes.Status201Created)
            : Results.Ok(json);
    }

    private static async Task<IResult> AbortAsync(HttpContext http, string id, UploadSessionService sessions, CancellationToken ct)
    {
        await EnsureOwnedAsync(http, sessions, id, ct).ConfigureAwait(false);
        await sessions.AbortAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static UploadStatusJson ToJson(UploadStatus status) =>
        new(status.UploadId, status.Path.Value, status.NextPart, status.BytesReceived, status.PartSize, status.ExpiresAt, status.DeclaredSize);

    /// <summary>FS §6.2: a session belongs to the key that began it. A session that exists but belongs to
    /// someone else is reported as 404, exactly like one that does not exist — the caller must not be able to
    /// probe for other keys' upload ids. Admin bypasses the check.</summary>
    private static async Task EnsureOwnedAsync(HttpContext http, UploadSessionService sessions, string id, CancellationToken ct)
    {
        var owner = await sessions.GetOwnerApiKeyIdAsync(id, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Upload '{id}' was not found.");

        if (ScopeGuards.HasAdminScope(http.User))
        {
            return;
        }

        if (!string.Equals(owner, RequireKeyId(http.User), StringComparison.Ordinal))
        {
            throw new NotFoundException($"Upload '{id}' was not found.");
        }
    }

    private static string RequireKeyId(ClaimsPrincipal user) =>
        user.FindFirst(PspsClaimTypes.Sub)?.Value
        ?? throw new UnauthorizedException("The request is not associated with an API key.");

    private static DateTimeOffset? ParseMtime(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            throw new ValidationException("mtime is not a valid RFC 3339 timestamp.");
        }

        return parsed;
    }
}

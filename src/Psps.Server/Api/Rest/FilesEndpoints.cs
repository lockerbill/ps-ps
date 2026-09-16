using System.Globalization;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary>Marker type only, so <c>ILogger&lt;FilesEndpointsMarker&gt;</c> can be injected into this static
/// class's minimal-API handlers (a static class cannot itself be an <c>ILogger&lt;T&gt;</c> type argument).</summary>
internal sealed class FilesEndpointsMarker;

public static class FilesEndpoints
{
    private const int DefaultLimit = 1000;
    private const int CopyBufferSize = 81920;

    public static IEndpointRouteBuilder MapFilesEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/files").WithTags("files");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("ListFiles");
        group.MapGet("/stat", StatAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("StatFile");
        group.MapMethods("/content", [HttpMethods.Get, HttpMethods.Head], ContentAsync)
            .RequireAuthorization(ScopePolicies.ReadOnly)
            .WithName("GetFileContent");
        group.MapPut("/content", PutContentAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("PutFileContent");
        group.MapPost("/move", MoveAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("MoveFile");
        group.MapPost("/copy", CopyAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("CopyFile");
        group.MapPost("/link", LinkAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("LinkFile");
        group.MapPost("/migrate", MigrateAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("MigrateFile");
        group.MapDelete("/", DeleteAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("DeleteFile");

        return app;
    }

    private static VirtualPath RequirePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new ValidationException("path is required");
        }

        return VirtualPath.Parse(path);
    }

    private static async Task<IResult> ListAsync(string? path, bool? recursive, string? cursor, int? limit, NamespaceService namespaceService, CancellationToken ct)
    {
        var vp = RequirePath(path);

        Page<NodeInfo> page;
        try
        {
            page = await namespaceService.ListAsync(vp, new ListOptions(recursive ?? false, cursor, limit ?? DefaultLimit), ct).ConfigureAwait(false);
        }
        catch (FormatException)
        {
            throw new ValidationException("invalid cursor");
        }

        return Results.Ok(new ListResponseJson(page.Items.Select(NodeJson.From).ToList(), page.NextCursor));
    }

    private static async Task<IResult> StatAsync(string? path, NamespaceService namespaceService, CancellationToken ct)
    {
        var vp = RequirePath(path);
        var info = await namespaceService.StatAsync(vp, ct).ConfigureAwait(false);
        return Results.Ok(NodeJson.From(info));
    }

    private static async Task<IResult> ContentAsync(
        HttpContext http,
        string? path,
        NamespaceService namespaceService,
        DownloadService download,
        ILogger<FilesEndpointsMarker> log,
        CancellationToken ct)
    {
        var vp = RequirePath(path);
        var info = await namespaceService.StatAsync(vp, ct).ConfigureAwait(false);

        if (info.Node.Kind != NodeKind.File || info.Blob is null)
        {
            // Not actually downloadable (a folder, or a file with no content — shouldn't normally happen).
            // DownloadService independently re-checks the same conditions and raises the precise Core
            // exception (ConflictException / BlobNotFoundException / PartitionUnavailableException) BEFORE
            // touching the adapter, so reuse it instead of duplicating those checks here. `await using`
            // guarantees the result is disposed even if that assumption is ever wrong.
            await using var unreachable = await download.OpenAsync(vp, null, ct).ConfigureAwait(false);
            throw new InvalidOperationException("unreachable: DownloadService.OpenAsync always throws when NamespaceService reports no content.");
        }

        var blob = info.Blob;
        var size = blob.Size;
        var etag = blob.ETag;
        var lastModified = info.Node.Mtime;

        if (IsNotModified(http.Request, etag, lastModified))
        {
            http.Response.Headers.ETag = etag;
            http.Response.Headers.LastModified = FormatHttpDate(lastModified);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var start = 0L;
        var end = size - 1;
        var isPartial = false;

        if (RangeHeader.TryParse(http.Request.Headers.Range, out var rangeStart, out var rangeEnd, out var suffixLength))
        {
            if (suffixLength is { } n)
            {
                var effective = Math.Min(n, size);
                start = size - effective;
                end = size - 1;
            }
            else
            {
                start = rangeStart!.Value;
                end = rangeEnd ?? size - 1;
            }

            if (start < 0 || start >= size || end < start)
            {
                http.Response.Headers.ContentRange = $"bytes */{size}";
                return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
            }

            if (end > size - 1)
            {
                end = size - 1;
            }

            isPartial = true;
        }

        var length = end - start + 1;
        SetContentHeaders(http.Response, info, size, isPartial, start, end, length);

        if (HttpMethods.IsHead(http.Request.Method))
        {
            http.Response.StatusCode = isPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            return Results.Empty;
        }

        var range = isPartial ? new ByteRange(start, end) : (ByteRange?)null;
        var result = await download.OpenAsync(vp, range, ct).ConfigureAwait(false);
        await using (result.ConfigureAwait(false))
        {
            http.Response.StatusCode = isPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;

            try
            {
                // The stream DownloadService hands back is already held to `length` and throws when the
                // provider ends early (having flagged the blob size-mismatch), so this is a plain copy.
                await result.Content.CopyToAsync(http.Response.Body, CopyBufferSize, ct).ConfigureAwait(false);
            }
            catch (TruncatedContentException ex)
            {
                // Headers (including Content-Length) are already on the wire, so the only honest signal
                // left is to kill the connection: a short body must never look like a complete one.
                log.LogError(ex, "Adapter stream for {Path} ended early; aborting the response", vp.Value);
                http.Abort();
            }
        }

        return Results.Empty;
    }

    private static async Task<IResult> PutContentAsync(HttpContext http, string? path, UploadService upload, CancellationToken ct)
    {
        var vp = RequirePath(path);

        if (http.Request.ContentLength is not { } length)
        {
            throw new LengthRequiredException("Content-Length is required.");
        }

        var contentType = http.Request.ContentType;
        var sha = NonEmpty(http.Request.Headers["X-Psps-Sha256"]);
        var partitionOverride = NonEmpty(http.Request.Headers["X-Psps-Partition"]);
        var failIfExists = http.Request.Headers.IfNoneMatch.Any(v => v == "*");

        var mtime = ParseMtime(NonEmpty(http.Request.Headers["X-Psps-Mtime"]), "X-Psps-Mtime");

        var request = new PutRequest(vp, http.Request.Body, length, contentType, mtime, sha, partitionOverride, failIfExists);
        var outcome = await upload.PutAsync(request, ct).ConfigureAwait(false);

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

    private static Task<IResult> MoveAsync(MoveCopyRequest? body, NamespaceService namespaceService, CancellationToken ct) =>
        ExecuteMoveOrCopyAsync(body, namespaceService.MoveAsync, ct);

    private static Task<IResult> CopyAsync(MoveCopyRequest? body, NamespaceService namespaceService, CancellationToken ct) =>
        ExecuteMoveOrCopyAsync(body, namespaceService.CopyAsync, ct);

    /// <summary>FS §8.1: a client that already knows a file's hash can skip the transfer entirely. 404
    /// <c>BlobNotFound</c> when nothing stored matches, which is the signal to fall back to a real upload.</summary>
    private static async Task<IResult> LinkAsync(LinkRequest? body, NamespaceService namespaceService, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Path) || string.IsNullOrEmpty(body.Sha256) || body.Size is null)
        {
            throw new ValidationException("'path', 'sha256' and 'size' are required.");
        }

        if (body.Size.Value < 0)
        {
            throw new ValidationException("'size' must not be negative.");
        }

        var path = VirtualPath.Parse(body.Path);
        var (info, created) = await namespaceService
            .LinkAsync(
                path,
                body.Sha256,
                body.Size.Value,
                body.Overwrite ?? false,
                ParseMtime(body.Mtime, "mtime"),
                NonEmpty(body.ContentType),
                ct)
            .ConfigureAwait(false);

        // 200 when an existing node was replaced, or when the path already referenced this exact blob and
        // nothing had to change — same 201/200 split as PUT /v1/files/content.
        var json = NodeJson.From(info);
        return created
            ? Results.Json(json, statusCode: StatusCodes.Status201Created)
            : Results.Ok(json);
    }

    /// <summary>FS §9: migration is always a job — it moves real bytes between two providers and the file has
    /// to stay readable throughout — so this is a <c>202</c> with the job row, never a synchronous answer.
    /// Admin, because it decides where a user's data physically lives.</summary>
    private static async Task<IResult> MigrateAsync(MigrateRequest? body, MigrationService migrations, CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Path) || string.IsNullOrEmpty(body.ToPartition))
        {
            throw new ValidationException("'path' and 'toPartition' are required.");
        }

        var job = await migrations
            .EnqueueMigrateAsync(VirtualPath.Parse(body.Path), body.ToPartition, ct)
            .ConfigureAwait(false);

        return Accepted(job);
    }

    private static async Task<IResult> ExecuteMoveOrCopyAsync(
        MoveCopyRequest? body,
        Func<VirtualPath, VirtualPath, bool, CancellationToken, Task<MoveOutcome>> operation,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.From) || string.IsNullOrEmpty(body.To))
        {
            throw new ValidationException("'from' and 'to' are required.");
        }

        var from = VirtualPath.Parse(body.From);
        var to = VirtualPath.Parse(body.To);
        var outcome = await operation(from, to, body.Overwrite ?? false, ct).ConfigureAwait(false);

        return outcome.Job is not null ? Accepted(outcome.Job) : Results.Ok(NodeJson.From(outcome.Node!));
    }

    private static async Task<IResult> DeleteAsync(HttpContext http, string? path, bool? recursive, bool? permanent, NamespaceService namespaceService, CancellationToken ct)
    {
        var vp = RequirePath(path);

        if (permanent == true && !ScopeGuards.HasAdminScope(http.User))
        {
            return ScopeGuards.Forbidden(http, "admin");
        }

        var outcome = await namespaceService.DeleteAsync(vp, recursive ?? false, permanent == true, ct).ConfigureAwait(false);
        return outcome.Job is not null ? Accepted(outcome.Job) : Results.NoContent();
    }

    /// <summary>FS §3.3: a folder operation over a subtree that holds files is a job, and the API says so with
    /// <c>202</c> plus the job row — the same shape <c>GET /v1/jobs/{id}</c> serves, so a client can poll the
    /// <c>Location</c> it is handed without parsing anything new.</summary>
    private static IResult Accepted(Job job) =>
        Results.Accepted($"/v1/jobs/{job.Id}", JobsEndpoints.ToJson(job));

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <summary>RFC 3339 text to <see cref="DateTimeOffset"/>, as a 400 <c>Validation</c> naming the field
    /// rather than a JSON/header binding failure.</summary>
    private static DateTimeOffset? ParseMtime(string? value, string field)
    {
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            throw new ValidationException($"{field} is not a valid RFC 3339 timestamp.");
        }

        return parsed;
    }

    private static bool IsNotModified(HttpRequest request, string etag, DateTimeOffset lastModified)
    {
        var ifNoneMatch = request.Headers.IfNoneMatch;
        if (ifNoneMatch.Count > 0)
        {
            foreach (var candidate in ifNoneMatch)
            {
                if (candidate is null)
                {
                    continue;
                }

                foreach (var rawToken in candidate.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                {
                    // RFC 7232 §2.3: a weak validator is prefixed "W/"; If-None-Match comparison against our
                    // (always strong) ETag is defined to ignore that prefix rather than treat it as a mismatch.
                    var token = rawToken.StartsWith("W/", StringComparison.Ordinal) ? rawToken[2..] : rawToken;
                    if (token == "*" || string.Equals(token, etag, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        var ifModifiedSince = request.Headers.IfModifiedSince;
        if (ifModifiedSince.Count > 0 &&
            DateTimeOffset.TryParse(ifModifiedSince[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var since))
        {
            return TruncateToSeconds(lastModified) <= TruncateToSeconds(since);
        }

        return false;
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Year, value.Month, value.Day, value.Hour, value.Minute, value.Second, value.Offset);

    private static string FormatHttpDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    private static void SetContentHeaders(HttpResponse response, NodeInfo info, long size, bool isPartial, long start, long end, long length)
    {
        var blob = info.Blob!;
        response.ContentType = info.Node.ContentType ?? "application/octet-stream";
        response.ContentLength = length;
        response.Headers.ETag = blob.ETag;
        response.Headers.LastModified = FormatHttpDate(info.Node.Mtime);
        response.Headers.AcceptRanges = "bytes";
        response.Headers["X-Psps-Sha256"] = blob.Sha256;

        if (info.Partition is not null)
        {
            response.Headers["X-Psps-Partition"] = info.Partition.Name;
        }

        if (isPartial)
        {
            response.Headers.ContentRange = $"bytes {start}-{end}/{size}";
        }
    }

}

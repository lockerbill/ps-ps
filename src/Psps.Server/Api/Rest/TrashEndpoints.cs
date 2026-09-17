using System.Text.Json;
using System.Xml;
using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>/v1/trash</c> (FS §7, §13): list what was deleted or overwritten, put it back, or get rid of
/// it for good. Listing is a read (<c>ro</c>); restoring and purging ONE NAMED entry change stored content,
/// so they need <c>rw</c> — the same scope the delete that filled the trash needed.
///
/// <para>The BULK purge needs <c>admin</c>, alongside the <c>permanent=true</c> flag on
/// <c>DELETE /v1/files</c>. It is unbounded, irreversible and destroys entries the caller never named: an
/// <c>rw</c> key that could call it would be able to delete a file and then empty the whole trash behind it,
/// which is strictly more destructive than the single operation the admin gate exists to protect.</para></summary>
public static class TrashEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public static IEndpointRouteBuilder MapTrashEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/trash").WithTags("trash");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("ListTrash");
        group.MapPost("/purge", PurgeAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("PurgeTrash");
        group.MapPost("/{id}/restore", RestoreAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("RestoreTrashEntry");
        group.MapDelete("/{id}", DeleteAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("PurgeTrashEntry");

        return app;
    }

    /// <summary><c>GET /v1/trash?cursor=&amp;limit=&amp;pathPrefix=</c> (FS §7), newest first.
    /// <c>pathPrefix</c> is a FOLDER filter on <c>originalPath</c>: a value that does not already end in
    /// <c>/</c> gets one appended, so <c>/vol/photos</c> selects what was under <c>/vol/photos/</c> and not
    /// also what was under <c>/vol/photos-2024/</c>. (The Core service takes the raw string prefix; the
    /// folder reading is this endpoint's contract with the client.)</summary>
    private static async Task<IResult> ListAsync(string? cursor, int? limit, string? pathPrefix, TrashService trash, CancellationToken ct)
    {
        var options = new TrashListOptions(
            string.IsNullOrEmpty(cursor) ? null : cursor,
            Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit),
            NormalisePrefix(pathPrefix));

        Page<TrashEntry> page;
        try
        {
            page = await trash.ListAsync(options, ct).ConfigureAwait(false);
        }
        // The base64url decode of a cursor is the only FormatException this call can raise, and it can only
        // raise it when the caller actually SENT a cursor — the filter keeps a FormatException from anywhere
        // else in the pipeline from being reported to the client as a bad cursor.
        catch (FormatException) when (options.Cursor is not null)
        {
            throw new ValidationException("invalid cursor");
        }

        return Results.Ok(new TrashListJson([.. page.Items.Select(TrashEntryJson.From)], page.NextCursor));
    }

    /// <summary>The body is OPTIONAL (FS §7). Both its fields have defaults, so "put it back where it came
    /// from" is a POST with no body and no content-type at all — what <c>curl -X POST</c> sends.
    ///
    /// <para>Which is why the body is read by hand rather than bound as a parameter. A bound JSON body makes
    /// the route ADVERTISE <c>application/json</c>, and a request that declares no content type then never
    /// matches this endpoint: it falls through to the S3 catch-all, which is mapped last precisely to take
    /// everything no REST route claimed (DS §10.2), and the caller gets an S3 XML document about signature
    /// algorithms instead of their file back. Reading it here leaves the route content-type-agnostic, and a
    /// body that IS sent still means exactly what it says.</para></summary>
    private static async Task<IResult> RestoreAsync(string id, HttpRequest request, TrashService trash, CancellationToken ct)
    {
        var body = await ReadOptionalRestoreBodyAsync(request, ct).ConfigureAwait(false);
        var toPath = string.IsNullOrEmpty(body?.ToPath) ? (VirtualPath?)null : VirtualPath.Parse(body.ToPath);
        var info = await trash.RestoreAsync(new RestoreRequest(id, toPath, body?.Overwrite ?? false), ct).ConfigureAwait(false);
        return Results.Ok(NodeJson.From(info));
    }

    /// <summary>Null for "nothing was sent" — no body, or one whose only content is whitespace — and the
    /// parsed document otherwise. A non-empty body that is not JSON is the caller's mistake and a 400
    /// <c>Validation</c>, not a silently ignored request.</summary>
    private static async Task<RestoreRequestJson?> ReadOptionalRestoreBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is 0)
        {
            return null;
        }

        if (!request.HasJsonContentType())
        {
            // A chunked request sends no Content-Length, so "no content type" is the only signal left that
            // there is nothing to read; a labelled non-JSON body is a different matter.
            return string.IsNullOrEmpty(request.ContentType)
                ? null
                : throw new ValidationException($"'{request.ContentType}' is not a JSON body.");
        }

        try
        {
            return await request.ReadFromJsonAsync<RestoreRequestJson>(ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new ValidationException("the request body is not valid JSON.");
        }
    }

    private static async Task<IResult> DeleteAsync(string id, TrashService trash, CancellationToken ct)
    {
        await trash.PurgeAsync(id, ct).ConfigureAwait(false);
        return Results.NoContent();
    }

    private static async Task<IResult> PurgeAsync(PurgeRequestJson? body, TrashService trash, CancellationToken ct)
    {
        var summary = await trash.PurgeOlderThanAsync(ParseOlderThan(body?.OlderThan), ct).ConfigureAwait(false);
        return Results.Ok(new PurgeResultJson(summary.Purged));
    }

    private static string? NormalisePrefix(string? pathPrefix) => pathPrefix switch
    {
        null or "" => null,
        var p when p.EndsWith('/') => p,
        var p => p + "/",
    };

    /// <summary>FS §7's <c>olderThan</c>: an ISO-8601 duration (<c>P30D</c>, <c>PT1H</c>, <c>PT0S</c> for
    /// "everything"). Anything else — a missing value, prose, a duration too large for a
    /// <see cref="TimeSpan"/>, or a NEGATIVE one, which would put the cutoff in the future and purge entries
    /// younger than the caller asked for — is a 400 <c>Validation</c> rather than a 500 or a silently
    /// surprising bulk delete.</summary>
    private static TimeSpan ParseOlderThan(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            throw new ValidationException("'olderThan' is required (an ISO-8601 duration, e.g. P30D).");
        }

        TimeSpan parsed;
        try
        {
            parsed = XmlConvert.ToTimeSpan(value);
        }
        // OverflowException, not just FormatException: "P1000000000D" is perfectly well-formed ISO-8601 and
        // still does not fit a TimeSpan. That is the caller's input being wrong, not the server failing.
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ValidationException($"'{value}' is not an ISO-8601 duration a retention window can hold (e.g. P30D, PT1H).");
        }

        return parsed < TimeSpan.Zero
            ? throw new ValidationException($"'{value}' must not be a negative duration.")
            : parsed;
    }
}

using System.Globalization;
using System.Xml;
using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Time;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary>Marker type only, so <c>ILogger&lt;ShareEndpointsMarker&gt;</c> can be injected into this static
/// class's minimal-API handlers.</summary>
internal sealed class ShareEndpointsMarker;

/// <summary><c>/v1/shares</c> (FS §10, §13): create, list and revoke public share links. All three need
/// <c>rw</c> — a share hands out a file's contents to anyone holding the URL, which is a change to who can
/// read the data, and revoking one is how that is taken back.
///
/// <para>The token exists in exactly one response, the <c>201</c> from <c>POST</c>, inside <c>url</c>.
/// Nothing here can ever give it out again: the index stores only its SHA-256.</para></summary>
public static class ShareEndpoints
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public static IEndpointRouteBuilder MapShareEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/shares").WithTags("shares");

        group.MapPost("/", CreateAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithJsonBodySizeLimit().WithName("CreateShare");
        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("ListShares");
        group.MapDelete("/{id}", RevokeAsync).RequireAuthorization(ScopePolicies.ReadWrite).WithName("RevokeShare");

        return app;
    }

    private static async Task<IResult> CreateAsync(
        HttpContext http,
        CreateShareRequestJson? body,
        ShareService shares,
        IPspsSettings settings,
        IClock clock,
        ILogger<ShareEndpointsMarker> log,
        CancellationToken ct)
    {
        if (body is null || string.IsNullOrEmpty(body.Path))
        {
            throw new ValidationException("'path' is required.");
        }

        var path = VirtualPath.Parse(body.Path);
        var expiresAt = ResolveExpiry(body, clock.UtcNow);

        // body.Password is passed through as it arrived: an explicit "" is the caller asking for an empty
        // password, which Core refuses, and turning it into null here would silently create an OPEN share.
        var created = await shares
            .CreateAsync(new CreateShareRequest(path, expiresAt, body.MaxDownloads, body.Password), ct)
            .ConfigureAwait(false);

        var share = created.Share;
        var json = new CreatedShareJson(
            share.Id,
            $"{ShareUrl.For(http.Request, settings, log)}/s/{created.Token}",
            share.ExpiresAt,
            path.Value,
            share.MaxDownloads,
            share.PasswordHash is not null);

        return Results.Json(json, statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> ListAsync(string? cursor, int? limit, ShareService shares, CancellationToken ct)
    {
        var effectiveCursor = string.IsNullOrEmpty(cursor) ? null : cursor;

        Page<ShareInfo> page;
        try
        {
            page = await shares
                .ListAsync(effectiveCursor, Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit), ct)
                .ConfigureAwait(false);
        }
        // The base64url decode of a cursor is the only FormatException this call can raise, and only when
        // the caller actually sent one — the same guard TrashEndpoints uses.
        catch (FormatException) when (effectiveCursor is not null)
        {
            throw new ValidationException("invalid cursor");
        }

        return Results.Ok(new SharePageJson([.. page.Items.Select(ShareJson.From)], page.NextCursor));
    }

    private static async Task<IResult> RevokeAsync(string id, ShareService shares, CancellationToken ct) =>
        Results.Ok(ShareJson.From(await shares.RevokeAsync(id, ct).ConfigureAwait(false)));

    /// <summary>FS §10: a share expires, always, and the caller says when with exactly one of
    /// <c>expiresIn</c> (an ISO-8601 duration) and <c>expiresAt</c> (an RFC 3339 instant). Neither is a
    /// request for a link that never dies; both is two answers to one question, and guessing which was meant
    /// is how a link outlives what its author intended.</summary>
    private static DateTimeOffset ResolveExpiry(CreateShareRequestJson body, DateTimeOffset now)
    {
        var hasDuration = !string.IsNullOrEmpty(body.ExpiresIn);
        var hasInstant = !string.IsNullOrEmpty(body.ExpiresAt);

        if (hasDuration == hasInstant)
        {
            throw new ValidationException("exactly one of 'expiresIn' and 'expiresAt' is required.");
        }

        if (hasInstant)
        {
            return DateTimeOffset.TryParse(body.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
                ? instant
                : throw new ValidationException($"'{body.ExpiresAt}' is not a valid RFC 3339 timestamp.");
        }

        TimeSpan duration;
        try
        {
            duration = XmlConvert.ToTimeSpan(body.ExpiresIn!);
        }
        // OverflowException as well as FormatException: "P1000000000D" is well-formed ISO-8601 and still
        // does not fit a TimeSpan. That is the caller's input being wrong, not the server failing.
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new ValidationException($"'{body.ExpiresIn}' is not an ISO-8601 duration (e.g. P7D, PT1H).");
        }

        // A duration past the end of time would make the addition below throw where the caller expects a
        // 400. A duration that merely lands in the past falls through to Core's "must expire in the future".
        return duration > DateTimeOffset.MaxValue - now
            ? throw new ValidationException($"'{body.ExpiresIn}' is further ahead than a date can be.")
            : now + duration;
    }
}

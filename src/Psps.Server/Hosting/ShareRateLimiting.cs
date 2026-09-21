using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Psps.Core.Options;
using Psps.Core.Security;
using Psps.Server.Api.Rest;

namespace Psps.Server.Hosting;

/// <summary>DS §9.4: the public share route is rate-limited per client address
/// (<c>share.rateLimitPerMinute</c>) and per token (<c>share.tokenRateLimitPerMinute</c>, 10/min), and
/// nothing else on the server is.
///
/// <para>It is registered as the <b>global</b> limiter because the alternative — a named policy on the one
/// route — would leave every other route unmeasured but still walk the middleware. Both partitioners answer
/// <see cref="RateLimitPartition.GetNoLimiter{TKey}"/> unless the chosen endpoint carries
/// <c>ShareRouteMarker</c>, so a REST or S3 request costs one metadata lookup and nothing else.</para>
///
/// <para>The two limits are chained rather than combined: a request must have a permit from its address's
/// budget AND from the token's, so neither a flood from one address across many links nor a flood against
/// one leaked link can spend the other's allowance.</para></summary>
internal static class ShareRateLimiting
{
    /// <summary>One partition for everything that is not a share request. Its name never appears anywhere;
    /// <c>GetNoLimiter</c> still wants a key.</summary>
    private const string NoLimiterKey = "-";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static IServiceCollection AddShareRateLimiting(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                PartitionedRateLimiter.Create<HttpContext, string>(PerAddress),
                PartitionedRateLimiter.Create<HttpContext, string>(PerToken));
            options.OnRejected = OnRejectedAsync;
        });

        return services;
    }

    /// <summary>The rejection is written here, by hand, for the same reason
    /// <see cref="PayloadTooLargeEnvelopeMiddleware"/> exists: the limiter answers without ever throwing, so
    /// <see cref="PspsExceptionHandler"/> never sees it and the response would otherwise be a bare 429 with
    /// no envelope and none of the share route's headers.</summary>
    private static async ValueTask OnRejectedAsync(OnRejectedContext context, CancellationToken ct)
    {
        var http = context.HttpContext;

        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var fromLease) ? fromLease : Window;
        var seconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));

        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);

        // Defensive: only a share request can be rejected at all, since everything else gets no limiter.
        if (IsShareRoute(http))
        {
            ShareResponseHeaders.Apply(http);
        }

        await ErrorEnvelope
            .WriteAsync(http, StatusCodes.Status429TooManyRequests, "RateLimited", "too many requests")
            .ConfigureAwait(false);
    }

    private static RateLimitPartition<string> PerAddress(HttpContext http)
    {
        if (!IsShareRoute(http))
        {
            return RateLimitPartition.GetNoLimiter(NoLimiterKey);
        }

        // Null for a connection with no remote address (an in-process TestServer request, a Unix socket):
        // one shared bucket is the safe reading, not an unlimited one.
        var address = http.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var permits = PermitsFor(http, static share => share.RateLimitPerMinute);

        return RateLimitPartition.GetFixedWindowLimiter($"ip:{address}", _ => FixedWindow(permits));
    }

    private static RateLimitPartition<string> PerToken(HttpContext http)
    {
        if (!IsShareRoute(http))
        {
            return RateLimitPartition.GetNoLimiter(NoLimiterKey);
        }

        var token = http.Request.RouteValues["token"] as string ?? string.Empty;
        var permits = PermitsFor(http, static share => share.TokenRateLimitPerMinute);

        // The key is the token's SHA-256, never the token: this table outlives the request, and the token is
        // a secret the server deliberately keeps only as a hash (FS §10).
        return RateLimitPartition.GetFixedWindowLimiter($"token:{ShareToken.HashOf(token)}", _ => FixedWindow(permits));
    }

    /// <summary>Read per request so a limit changed in <c>appsettings.json</c> applies to partitions created
    /// after the change. A partition already in flight keeps the options it was made with until it falls
    /// idle and is reclaimed — a fixed window cannot be resized underneath the requests counting against it.
    ///
    /// <para><c>Math.Max(1, …)</c> is not for the value <c>SettingsCatalog</c> lets through
    /// <c>PATCH /v1/config</c> with — that path already rejects anything outside 1–10,000
    /// (<c>share.rateLimitPerMinute</c>/<c>share.tokenRateLimitPerMinute</c>). It guards the OTHER way these
    /// options reach the process: <c>appsettings.json</c>/env/command-line binding straight onto
    /// <see cref="PspsOptions"/>, which the catalog never sees. <see cref="FixedWindowRateLimiterOptions.PermitLimit"/>
    /// must be positive or the limiter throws on first use, so a misconfigured <c>0</c> there degrades to one
    /// request per minute — silently, but running — rather than taking the whole share route down.</para></summary>
    private static int PermitsFor(HttpContext http, Func<ShareOptions, int> select)
    {
        var settings = http.RequestServices.GetRequiredService<IPspsSettings>();
        return Math.Max(1, select(settings.Share));
    }

    private static FixedWindowRateLimiterOptions FixedWindow(int permits) => new()
    {
        PermitLimit = permits,
        Window = Window,
        QueueLimit = 0,
        AutoReplenishment = true,
    };

    private static bool IsShareRoute(HttpContext http) =>
        http.GetEndpoint()?.Metadata.GetMetadata<ShareRouteMarker>() is not null;
}

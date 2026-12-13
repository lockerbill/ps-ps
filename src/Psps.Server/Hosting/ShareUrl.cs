using Psps.Core.Options;

namespace Psps.Server.Hosting;

/// <summary>The origin a share link is built on (FS §10, §18): <c>server.publicUrl</c> when it is set, and
/// otherwise the authority of the request that asked for the link.
///
/// <para>The fallback is a guess — right when clients reach ps-ps directly, wrong behind a proxy that was
/// never told to forward its headers — so it is announced once per process rather than in silence. Once, not
/// once per request: a share-heavy server would otherwise fill its log with a line that says nothing new.</para></summary>
internal static class ShareUrl
{
    private static int _warned;

    /// <summary>The origin with no trailing slash, so the caller appends <c>/s/{token}</c>.</summary>
    public static string For(HttpRequest request, IPspsSettings settings, ILogger log)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(log);

        var configured = settings.Server.PublicUrl;
        if (!string.IsNullOrEmpty(configured))
        {
            return configured.TrimEnd('/');
        }

        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            log.LogWarning(
                "server.publicUrl is not set, so share URLs are being built from the requesting host; set it (FS §18) if clients do not reach this server directly");
        }

        // After UseForwardedHeaders where it applies (server.trustedProxies), so a proxy that IS trusted
        // gives the scheme and host the client actually used.
        return $"{request.Scheme}://{request.Host}";
    }
}

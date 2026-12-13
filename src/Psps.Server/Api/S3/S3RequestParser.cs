using Microsoft.AspNetCore.Http.Features;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Api.S3;

/// <summary>Which bucket and key a request addresses (FS §14.1) and what the signature was computed over
/// (DS §9.3). Both path-addressing styles land here: path-style <c>/photos/2025/a.jpg</c> and, when
/// <c>s3.virtualHostBase</c> is configured, virtual-hosted <c>photos.s3.example.com/2025/a.jpg</c>.</summary>
public static class S3RequestParser
{
    /// <summary>Bucket and key. <c>Bucket</c> is null only for a request to <c>/</c> in path style;
    /// <c>Key</c> is the empty string for a bucket-level operation. Keys arrive decoded (Kestrel does that),
    /// which is what the namespace wants — the raw form is only ever needed for the signature, see
    /// <see cref="RawPath"/>.</summary>
    public static (string? Bucket, string Key) ResolveBucketAndKey(HttpRequest request, string? virtualHostBase)
    {
        ArgumentNullException.ThrowIfNull(request);

        var path = request.Path.Value ?? "/";

        if (TryVirtualHostBucket(request.Host.Host, virtualHostBase, out var hosted))
        {
            return (hosted, path.TrimStart('/'));
        }

        var trimmed = path.TrimStart('/');
        if (trimmed.Length == 0)
        {
            return (null, "");
        }

        var slash = trimmed.IndexOf('/', StringComparison.Ordinal);
        return slash < 0
            ? (trimmed, "")
            : (trimmed[..slash], trimmed[(slash + 1)..]);
    }

    /// <summary>True when <paramref name="host"/> is <c>&lt;bucket&gt;.&lt;base&gt;</c>. The port is already
    /// off (<c>HostString.Host</c>), and an empty or dotted label is not a bucket, so
    /// <c>a.b.s3.example.com</c> addresses no bucket rather than one called <c>a.b</c>.</summary>
    public static bool TryVirtualHostBucket(string? host, string? virtualHostBase, out string bucket)
    {
        bucket = "";

        if (string.IsNullOrEmpty(host) || string.IsNullOrWhiteSpace(virtualHostBase))
        {
            return false;
        }

        var suffix = "." + virtualHostBase.Trim().TrimStart('.');
        if (host.Length <= suffix.Length || !host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var label = host[..^suffix.Length];
        if (label.Length == 0 || label.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        bucket = label.ToLowerInvariant();
        return true;
    }

    /// <summary>The path exactly as the client sent it, which is the canonical URI verbatim (DS §9.3).
    /// Taken from <see cref="IHttpRequestFeature.RawTarget"/> — <c>HttpRequest.Path.Value</c> is already
    /// percent-decoded by the host, so signing over it would fail for every key containing a space, a
    /// percent or any non-ASCII character. Only when no raw target is available (a server that does not
    /// expose one) does this fall back to re-encoding the decoded path, which is the documented fallback
    /// <see cref="SigV4Canonical.CanonicalUri"/> exists for.</summary>
    public static string RawPath(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var rawTarget = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (!string.IsNullOrEmpty(rawTarget))
        {
            var mark = rawTarget.IndexOf('?', StringComparison.Ordinal);
            var path = mark < 0 ? rawTarget : rawTarget[..mark];

            // A raw target may legitimately be "*" (OPTIONS) or an absolute-form URI; the verifier does no
            // normalisation of its own, so anything that is not already an origin-form path goes through
            // the fallback rather than into the canonical request as-is.
            if (path.StartsWith('/'))
            {
                return path;
            }
        }

        return SigV4Canonical.CanonicalUri(request.Path.Value ?? "/");
    }

    /// <summary>The request as SigV4 verification sees it: the raw path, the decoded query pairs (the
    /// canonicaliser encodes them once itself) and a single-value header lookup that joins repeated headers
    /// with a comma in the order they were sent, which is the SigV4 rule.</summary>
    public static SigV4RequestView CreateView(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var query = new List<KeyValuePair<string, string?>>();
        foreach (var (key, values) in request.Query)
        {
            if (values.Count == 0)
            {
                query.Add(new KeyValuePair<string, string?>(key, ""));
                continue;
            }

            foreach (var value in values)
            {
                query.Add(new KeyValuePair<string, string?>(key, value ?? ""));
            }
        }

        return new SigV4RequestView(
            request.Method,
            RawPath(request),
            query,
            name =>
            {
                if (!request.Headers.TryGetValue(name, out var values) || values.Count == 0)
                {
                    return null;
                }

                return values.Count == 1 ? values[0] : string.Join(',', values.ToArray());
            });
    }
}

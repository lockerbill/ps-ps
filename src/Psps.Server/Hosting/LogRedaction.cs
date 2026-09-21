using Serilog.Core;
using Serilog.Events;

namespace Psps.Server.Hosting;

/// <summary>Serilog enricher that masks the VALUE of any log event property whose NAME matches <c>*secret*</c>,
/// <c>*token*</c>, <c>*key*</c> or <c>authorization</c> (case-insensitive, DS §9.4) — belt-and-suspenders
/// against a call site accidentally logging a secret/token/key as a structured property.
///
/// Naming rule for anything that intentionally surfaces part of a credential (FS §12.1: an API key's prefix
/// is public information, the key itself never is): never call the property <c>*Key*</c> — spell it
/// <c>...Prefix</c>/<c>...Id</c>/etc. instead. <see cref="Patterns"/> below does not contain "prefix", so a
/// property merely *ending* in "Prefix" (e.g. request logging's <c>AuthPrefix</c>, set in
/// <c>PspsServer.ConfigurePipeline</c>'s <c>UseSerilogRequestLogging</c> enrichment) is never masked — but a
/// literally-named <c>KeyPrefix</c> WOULD be, because it still contains "key". This is deliberate: rename
/// around the pattern rather than special-case the enricher.</summary>
public sealed class LogRedactionEnricher : ILogEventEnricher
{
    private static readonly string[] Patterns = ["secret", "token", "key", "authorization"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);
        ArgumentNullException.ThrowIfNull(propertyFactory);

        List<string>? toRedact = null;
        foreach (var name in logEvent.Properties.Keys)
        {
            if (ShouldRedact(name))
            {
                (toRedact ??= []).Add(name);
            }
        }

        if (toRedact is null)
        {
            return;
        }

        foreach (var name in toRedact)
        {
            logEvent.AddOrUpdateProperty(propertyFactory.CreateProperty(name, "***"));
        }
    }

    private static bool ShouldRedact(string propertyName)
    {
        foreach (var pattern in Patterns)
        {
            if (propertyName.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>Keeps a share token out of every log line (FS §10, DS §9.4).
///
/// <para>A share token is a bearer credential that travels in the URL PATH, so it lands in the
/// <c>RequestPath</c> property — and not only on Serilog's own request-completion line. ASP.NET Core opens a
/// logging scope per request carrying <c>RequestId</c> and <c>RequestPath</c>, which
/// <c>Enrich.FromLogContext</c> attaches to EVERY event written while that request is in flight: a framework
/// warning, an S3Router refusal, our own `Served share` line. Sanitising the request logger's own properties
/// (<c>RequestLoggingOptions.GetMessageTemplateProperties</c>) fixes exactly one of those and leaves the
/// rest, so the rewrite belongs here, where it sees them all before any sink does.</para>
///
/// <para>The match is the path prefix rather than the route's endpoint metadata because an enricher has no
/// <c>HttpContext</c> — and it is a sound signal: <c>s</c> is in <c>PathRules.ReservedVolumeNames</c>
/// precisely so nothing else can ever be addressed under it. Replacing the whole value also drops any query
/// string, which is what keeps a password sent as <c>?p=</c> out of the log whichever way
/// <c>IncludeQueryInRequestPath</c> is set.</para>
///
/// <para>The comparison is case-INSENSITIVE because ASP.NET Core matches route literals that way:
/// <c>GET /S/&lt;token&gt;</c> reaches the share route and serves the file, so it has to be redacted like any
/// other spelling of it. A redaction a caller can step around by holding down shift is not one.</para>
///
/// <para><b>Only the first segment after <c>/s/</c> is the token.</b> Everything past it — a further path
/// segment, or a query string that may carry the share's password as <c>?p=</c> — is dropped in the same
/// stroke rather than kept: every one of those is either the token itself or a secret this route accepts (FS
/// §10), so nothing beyond the first segment is safe to log verbatim. This is narrower than replacing the
/// whole value outright (the earlier behaviour, which over-redacted a path like <c>/s/&lt;token&gt;/extra</c>
/// down to nothing after the token).</para>
///
/// <para><b>Every other path's query string</b> — an S3 presigned URL's <c>X-Amz-Signature</c>,
/// <c>X-Amz-Credential</c> or <c>X-Amz-Security-Token</c> chief among them — is redacted parameter-by-name
/// rather than dropped wholesale, wherever it appears: not only under <c>/s/</c>, and not gated on
/// <c>RequestLoggingOptions.IncludeQueryInRequestPath</c>, because this enricher runs on every event that
/// carries a <c>RequestPath</c> property however that property was built, present or future.</para></summary>
public sealed class RequestPathRedactionEnricher : ILogEventEnricher
{
    private const string PropertyName = "RequestPath";
    private const string SharePrefix = "/s/";
    private const string ShareRoute = "/s/{token}";
    private const string RedactedValue = "***";

    /// <summary>Query parameter NAMES (ordinal-ignore-case) whose value is a bearer credential in its own
    /// right (DS §9.3) — an S3 presigned URL puts each of these in the query string, where a plain access log
    /// would otherwise write it to disk in the clear.</summary>
    private static readonly string[] SecretQueryKeys = ["X-Amz-Signature", "X-Amz-Credential", "X-Amz-Security-Token"];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        if (!logEvent.Properties.TryGetValue(PropertyName, out var value) || value is not ScalarValue { Value: string path })
        {
            return;
        }

        var redacted = IsShareRequest(path) ? RedactShareRequest(path) : RedactQuerySecrets(path);

        if (!string.Equals(redacted, path, StringComparison.Ordinal))
        {
            // A ScalarValue, not propertyFactory.CreateProperty: this is a literal replacement, and the
            // rendered message is built from the properties, so the template's {RequestPath} renders this.
            logEvent.AddOrUpdateProperty(new LogEventProperty(PropertyName, new ScalarValue(redacted)));
        }
    }

    private static bool IsShareRequest(string path) =>
        path.Length > SharePrefix.Length && path.StartsWith(SharePrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Keeps path segments after the token, drops everything from the first <c>?</c> on (see the
    /// type's remarks).</summary>
    private static string RedactShareRequest(string path)
    {
        var rest = path[SharePrefix.Length..];
        var queryStart = rest.IndexOf('?', StringComparison.Ordinal);
        var pathOnly = queryStart < 0 ? rest : rest[..queryStart];

        var slash = pathOnly.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? ShareRoute : ShareRoute + pathOnly[slash..];
    }

    /// <summary>Leaves the path and every query parameter alone except the handful whose value is itself a
    /// secret, whose value becomes <see cref="RedactedValue"/> in place.</summary>
    private static string RedactQuerySecrets(string path)
    {
        var queryStart = path.IndexOf('?', StringComparison.Ordinal);
        if (queryStart < 0)
        {
            return path;
        }

        var pairs = path[(queryStart + 1)..].Split('&');
        var changed = false;

        for (var i = 0; i < pairs.Length; i++)
        {
            var eq = pairs[i].IndexOf('=', StringComparison.Ordinal);
            if (eq < 0 || !IsSecretKey(pairs[i][..eq]))
            {
                continue;
            }

            pairs[i] = $"{pairs[i][..eq]}={RedactedValue}";
            changed = true;
        }

        return changed ? path[..(queryStart + 1)] + string.Join('&', pairs) : path;
    }

    private static bool IsSecretKey(string name)
    {
        foreach (var key in SecretQueryKeys)
        {
            if (string.Equals(name, key, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}

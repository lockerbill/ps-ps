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
/// other spelling of it. A redaction a caller can step around by holding down shift is not one.</para></summary>
public sealed class RequestPathRedactionEnricher : ILogEventEnricher
{
    private const string PropertyName = "RequestPath";
    private const string SharePrefix = "/s/";
    private const string ShareRoute = "/s/{token}";

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        if (logEvent.Properties.TryGetValue(PropertyName, out var value) &&
            value is ScalarValue { Value: string path } &&
            path.Length > SharePrefix.Length &&
            path.StartsWith(SharePrefix, StringComparison.OrdinalIgnoreCase))
        {
            // A ScalarValue, not propertyFactory.CreateProperty: this is a literal replacement, and the
            // rendered message is built from the properties, so the template's {RequestPath} renders this.
            logEvent.AddOrUpdateProperty(new LogEventProperty(PropertyName, new ScalarValue(ShareRoute)));
        }
    }
}

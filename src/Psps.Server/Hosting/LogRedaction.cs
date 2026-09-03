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

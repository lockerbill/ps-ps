using Serilog.Core;
using Serilog.Events;

namespace Psps.Server.Hosting;

/// <summary>Serilog enricher that masks the VALUE of any log event property whose NAME matches <c>*secret*</c>,
/// <c>*token*</c>, <c>*key*</c> or <c>authorization</c> (case-insensitive, DS §9.4) — belt-and-suspenders
/// against a call site accidentally logging a secret/token/key as a structured property. The API key prefix
/// that request logging deliberately surfaces (never the key itself, FS §12.1) is pushed under the property
/// name <c>AuthPrefix</c>, which matches none of these patterns, so it is never masked.</summary>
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

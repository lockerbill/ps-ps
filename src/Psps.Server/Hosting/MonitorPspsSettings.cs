using Microsoft.Extensions.Options;
using Psps.Core.Options;

namespace Psps.Server.Hosting;

/// <summary>The Server-side <see cref="IPspsSettings"/> (FS §18, DS §12): reads
/// <see cref="IOptionsMonitor{TOptions}.CurrentValue"/>, which is re-bound whenever the configuration root
/// signals a reload — including the one <see cref="SettingsConfigurationProvider"/> raises after
/// <c>PATCH /v1/config</c> writes a <c>settings</c> row. Nothing in Core is rebuilt or re-registered for a
/// settings change; a service simply sees a different value on its next read, which is why Core depends on the
/// interface and never on <c>IOptions</c>.</summary>
public sealed class MonitorPspsSettings(IOptionsMonitor<PspsOptions> monitor) : IPspsSettings
{
    public PspsOptions Current => monitor.CurrentValue;
}

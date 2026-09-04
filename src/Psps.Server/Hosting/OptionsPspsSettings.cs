using Microsoft.Extensions.Options;
using Psps.Core.Options;

namespace Psps.Server.Hosting;

/// <summary>M2.3 implementation of <see cref="IPspsSettings"/>: the bound <see cref="PspsOptions"/> as-is.
/// M2.5 replaces it with an <c>IOptionsMonitor</c>-backed one so <c>PATCH /v1/config</c> writes to the
/// <c>settings</c> table are reflected without a restart (FS §18, DS §12); nothing outside this class needs
/// to change when it does, which is the whole point of Core depending on the interface.</summary>
public sealed class OptionsPspsSettings(IOptions<PspsOptions> options) : IPspsSettings
{
    public PlacementOptions Placement => options.Value.Placement;

    public HealthOptions Health => options.Value.Health;
}

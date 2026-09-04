using Psps.Core.Options;

namespace Psps.Core.Tests.Fakes;

/// <summary>Mutable <see cref="IPspsSettings"/> for unit tests: starts at the <see cref="PspsOptions"/>
/// defaults and lets a test change a section in place, the way <c>PATCH /v1/config</c> will at runtime.</summary>
public sealed class FakePspsSettings : IPspsSettings
{
    public PlacementOptions Placement { get; set; } = new();

    public HealthOptions Health { get; set; } = new();
}

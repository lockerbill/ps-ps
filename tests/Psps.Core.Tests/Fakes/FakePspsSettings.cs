using Psps.Core.Options;

namespace Psps.Core.Tests.Fakes;

/// <summary>Mutable <see cref="IPspsSettings"/> for unit tests: starts at the <see cref="PspsOptions"/>
/// defaults and lets a test change a section in place, the way <c>PATCH /v1/config</c> does at runtime.
/// <see cref="Placement"/> and <see cref="Health"/> shadow the interface's default implementations so a test
/// holding the concrete type can still reach them without a cast.</summary>
public sealed class FakePspsSettings : IPspsSettings
{
    public PspsOptions Current { get; set; } = new();

    public PlacementOptions Placement => Current.Placement;

    public HealthOptions Health => Current.Health;
}

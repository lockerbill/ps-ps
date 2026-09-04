namespace Psps.Core.Options;

/// <summary>Runtime accessor for the tunable settings (FS §18, DS §12): the effective value of a key is the
/// <c>settings</c>-table override when one exists, otherwise the <see cref="PspsOptions"/> value. Core reads
/// configuration only through this interface, so it needs no options/DI package reference and services pick
/// up a <c>PATCH /v1/config</c> without being rebuilt.
///
/// <para>M2.3 exposes only the sections the placement path needs; M2.5 backs it with
/// <c>IOptionsMonitor&lt;PspsOptions&gt;</c> and grows it to the full FS §18 key list.</para></summary>
public interface IPspsSettings
{
    PlacementOptions Placement { get; }

    HealthOptions Health { get; }
}

namespace Psps.Core.Adapters;

/// <summary>Where <see cref="AdapterRegistry"/> sends a secret an adapter learned at run time — a rotated OAuth
/// refresh token (DS §9.1, ADR-0026) — to be written back into the partition's stored config. The registry is
/// a singleton and <c>PartitionService</c>, which does the actual write (<c>PersistSecretAsync</c>), is
/// scoped, so the host supplies an implementation that opens a scope per call.
///
/// <para>Best-effort by contract: an implementation catches and logs its own failure (partition id and field
/// name only, never the value) and does not throw. The provider has already issued the value; failing the
/// provider call that obtained it would turn an index hiccup into a provider outage.</para></summary>
public interface IPartitionSecretWriter
{
    Task PersistSecretAsync(string partitionId, string field, string value, CancellationToken ct);
}

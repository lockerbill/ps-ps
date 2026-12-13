namespace Psps.Core.Domain;

/// <summary>DS §3.2 "partitions" entity. Plain class used directly as an EF entity by Psps.Index.</summary>
public sealed class Partition
{
    public required string Id { get; set; }

    public required string Name { get; set; }

    public required string Provider { get; set; }

    public string Root { get; set; } = "ps-ps";

    public PartitionState State { get; set; } = PartitionState.Active;

    public long? CapacityBytes { get; set; }

    public long? CapacityOverrideBytes { get; set; }

    /// <summary>A cap recorded by the upload path when the provider refused bytes for lack of space
    /// (FS §5.4 step 6). It clamps the effective capacity — see
    /// <see cref="PartitionCapacity.EffectiveCapacityBytes(Partition)"/> — without touching either the
    /// provider-reported <see cref="CapacityBytes"/> or the user's <see cref="CapacityOverrideBytes"/>, and
    /// the next successful health check clears it. Null means no shrink is in force.</summary>
    public long? CapacityShrunkBytes { get; set; }

    public long UsedBytes { get; set; }

    public long ReservedBytes { get; set; }

    public long? ProviderUsedBytes { get; set; }

    public long HeadroomBytes { get; set; } = 512L * 1024 * 1024;

    public double HeadroomPercent { get; set; } = 2;

    public int Priority { get; set; }

    public List<string> Tags { get; set; } = [];

    /// <summary>Provider config JSON; fields marked "x-secret" by the adapter's ConfigSchema are encrypted ("enc:v1:...").</summary>
    public string ConfigJson { get; set; } = "{}";

    public bool HealthOk { get; set; } = true;

    public DateTimeOffset? HealthCheckedAt { get; set; }

    public string? HealthError { get; set; }

    public bool AuthFailure { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public bool Drained { get; set; }

    /// <summary>State to restore when health checks recover an <see cref="PartitionState.Unreachable"/>
    /// partition (FS §4.3). Lowercase state text, same encoding as <see cref="State"/>; null otherwise.</summary>
    public string? PreviousState { get; set; }
}

namespace Psps.Core.Domain;

/// <summary>DS §3.2 "reservations" entity. Plain class used directly as an EF entity by Psps.Index.
/// `partitions.reserved_bytes` is a cached sum of this table (DS §3.3).</summary>
public sealed class Reservation
{
    public required string Id { get; set; }

    public required string PartitionId { get; set; }

    public long Bytes { get; set; }

    /// <summary>"request" | "upload" | "job".</summary>
    public required string OwnerKind { get; set; }

    /// <summary>Nullable for "request" (single-shot uploads have no owning row).</summary>
    public string? OwnerId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

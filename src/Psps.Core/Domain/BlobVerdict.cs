namespace Psps.Core.Domain;

/// <summary>One verification's finding about one blob, together with the row identity that finding was
/// decided from (DS §8.7). Everything that judges a blob — a rescan's compare, a scrub's stamp, a
/// migration's hash-mismatch mark — states its verdict this way, and
/// <see cref="Abstractions.Index.IBlobRepository.TryStampVerdictAsync"/> records it only while the row is
/// still that blob.
///
/// <para>The identity is the point. A scrub reads a blob, stats it for minutes, and decides; a rescan lists
/// a partition, meets an object and decides. Neither holds a lock, so an overwrite or a migration can commit
/// in between, and a whole-row write of the snapshot they started from would stamp <c>partition_id</c>,
/// <c>holder_node_id</c> and <c>provider_ref</c> back to where the blob USED to be — re-pointing a live blob
/// at an object somebody else has already abandoned.</para></summary>
/// <param name="BlobId">The blob the verdict is about.</param>
/// <param name="PartitionId">The partition the verdict was decided against.</param>
/// <param name="HolderNodeId">The holder node the verdict was decided against.</param>
/// <param name="ProviderRef">The provider ref the verdict was decided against.</param>
/// <param name="Status">The finding.</param>
/// <param name="Detail">What an operator needs to act on it, or null for a clean <c>ok</c>.</param>
/// <param name="VerifiedAt">The instant to record as <c>last_verified_at</c>.</param>
/// <param name="NewProviderRef">A provider ref to write WITH the verdict — the rescan is the authority on
/// where an object is, and an index restored from an older snapshot may hold a ref from before a move. Null
/// leaves the column alone.</param>
/// <param name="ProviderHash">A provider hash learned while verifying, recorded only onto a row that has
/// none: a hash is learned, never corrected (ADR-0016).</param>
/// <param name="ProviderHashKind">The algorithm <paramref name="ProviderHash"/> names.</param>
public sealed record BlobVerdict(
    string BlobId,
    string PartitionId,
    string HolderNodeId,
    string ProviderRef,
    VerifyStatus Status,
    string? Detail,
    DateTimeOffset VerifiedAt,
    string? NewProviderRef = null,
    string? ProviderHash = null,
    string? ProviderHashKind = null);

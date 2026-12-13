using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IBlobRepository
{
    Task<Blob?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Blob blob, CancellationToken ct);

    /// <summary>Writes every column EXCEPT <c>ref_count</c>, which only
    /// <see cref="AdjustRefCountAsync"/> may change — the same rule the partition counters follow, and for
    /// the same reason: a caller's <see cref="Blob"/> snapshot may already be behind a concurrent
    /// reference add or remove.</summary>
    Task UpdateAsync(Blob blob, CancellationToken ct);

    Task DeleteAsync(string id, CancellationToken ct);

    /// <summary>M3 uses this for dedup; implemented now. Joins a live canonical node on an active|readonly partition.</summary>
    Task<Blob?> FindLiveAsync(string sha256, long size, CancellationToken ct);

    /// <summary>One narrow <c>UPDATE blobs SET ref_count = ref_count + @delta WHERE id = @id</c> (DS §8.3).
    /// The only writer of <c>ref_count</c>, so adding and removing references never races through a stale
    /// entity snapshot.</summary>
    Task AdjustRefCountAsync(string id, int delta, CancellationToken ct);

    /// <summary>Batch load by id, for resolving many nodes' blobs in one round trip (e.g. a listing page).
    /// Order is unspecified; missing ids are simply absent from the result.</summary>
    Task<IReadOnlyList<Blob>> GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct);

    /// <summary>Every blob on a partition, regardless of its holder node's state (live, trashed, or missing),
    /// batched internally. Used by partition force-removal, which must reach blobs whose holder is not live.</summary>
    IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, CancellationToken ct);

    /// <summary>The same walk, resumed: yields the partition's blobs in <c>id</c> order starting STRICTLY
    /// after <paramref name="afterId"/> (null = from the beginning). A drain or a scrub checkpoints the last
    /// id it finished and comes back here, so a resumed pass does not re-walk what it already did.</summary>
    IAsyncEnumerable<Blob> StreamByPartitionAsync(string partitionId, string? afterId, CancellationToken ct);

    /// <summary>Every blob in the index, across partitions, in <c>id</c> order and resumable the same way —
    /// the whole-system sweep behind a rebalance plan and an unfiltered scrub.</summary>
    IAsyncEnumerable<Blob> StreamAllAsync(string? afterId, CancellationToken ct);

    /// <summary>Blobs whose <c>verify_status</c> is one of <paramref name="statuses"/>, in <c>id</c> order,
    /// optionally one partition only. Keyset paging: the cursor is base64url of the last item's id
    /// (<c>GET /v1/integrity/issues</c>).</summary>
    Task<Page<Blob>> ListByVerifyStatusAsync(
        IReadOnlyCollection<VerifyStatus> statuses,
        string? partitionId,
        string? cursor,
        int limit,
        CancellationToken ct);

    /// <summary>How many blobs carry each <see cref="VerifyStatus"/>. Every status is present, zero included,
    /// so <c>GET /v1/status</c> reports a complete integrity picture without the caller having to know which
    /// statuses happened to be absent.</summary>
    Task<IReadOnlyDictionary<VerifyStatus, int>> CountByVerifyStatusAsync(CancellationToken ct);

    /// <summary>The sum of <c>size</c> over a partition's blobs — what a rebalance weighs partitions by, and
    /// what a rescan compares the cached <c>used_bytes</c> against. Zero for a partition with no blobs.</summary>
    Task<long> SumSizeByPartitionAsync(string partitionId, CancellationToken ct);

    /// <summary>Rescan phase 2: every blob on <paramref name="partitionId"/> that was CREATED before
    /// <paramref name="seenBefore"/> and whose <c>last_verified_at</c> is before it (or null) is one the walk
    /// did not meet, so it becomes <see cref="VerifyStatus.Missing"/> with
    /// <c>verify_detail = "not found by rescan"</c>. Returns how many were flagged. One narrow UPDATE, never
    /// a read-modify-write: a rescan can touch every row on a partition.
    ///
    /// <para>The <c>created_at</c> half of that condition is what makes the sweep safe to run against a live
    /// system. A rescan holds no path locks, so uploads commit while it walks; a blob committed after the
    /// walk's listing was taken has a null <c>last_verified_at</c> and was never in the walk's reach, and
    /// flagging it would hide a just-uploaded file (with <c>adoptMissingAsDeleted</c>) and let the next
    /// rescan import its object a second time.</para></summary>
    Task<int> MarkUnseenMissingAsync(string partitionId, DateTimeOffset seenBefore, CancellationToken ct);

    /// <summary>Records a verification's finding — <c>verify_status</c>, <c>verify_detail</c>,
    /// <c>last_verified_at</c>, and optionally <c>provider_ref</c> and a learned provider hash — ONLY while
    /// <c>partition_id</c>, <c>holder_node_id</c> and <c>provider_ref</c> still equal the values the verdict
    /// was decided from. Returns whether the row was written; false means the blob moved (or is gone) and
    /// the caller must treat its finding as void.
    ///
    /// <para>One narrow conditional UPDATE, never a read-modify-write, for the reason
    /// <see cref="UpdateAsync"/>'s remark about <c>ref_count</c> already gives on a smaller scale: a verdict
    /// takes minutes to reach and <see cref="UpdateAsync"/> writes every other column, so stamping the
    /// caller's snapshot would silently undo an overwrite or a migration that committed while the blob was
    /// being verified (DS §8.7, §8.8). A provider hash is only ever LEARNED: the value is ignored when the
    /// row already carries one.</para></summary>
    Task<bool> TryStampVerdictAsync(BlobVerdict verdict, CancellationToken ct);
}

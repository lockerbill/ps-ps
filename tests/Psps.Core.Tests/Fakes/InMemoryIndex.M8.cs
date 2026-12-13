using System.Runtime.CompilerServices;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;

namespace Psps.Core.Tests.Fakes;

/// <summary>M8 additions: the two new tables (<c>rebalance_plans</c>, <c>index_snapshots</c>) and the blob
/// queries migration, rebalance, scrub and rescan read the index through — resumable streams, the
/// verify-status listing, and the rescan's "everything I did not see is missing" sweep. All of it runs over
/// the dictionaries the main file already holds.</summary>
public sealed partial class InMemoryIndex
{
    private readonly Dictionary<string, RebalancePlan> _rebalancePlans = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IndexSnapshot> _indexSnapshots = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, RebalancePlan> RebalancePlans => _rebalancePlans;

    public IReadOnlyDictionary<string, IndexSnapshot> IndexSnapshots => _indexSnapshots;

    // ---------------------------------------------------------------- IRebalancePlanRepository

    Task IRebalancePlanRepository.AddAsync(RebalancePlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);

        if (_rebalancePlans.ContainsKey(plan.Id))
        {
            throw new AlreadyExistsException($"Rebalance plan '{plan.Id}' already exists.");
        }

        _rebalancePlans[plan.Id] = CopyOf(plan);
        return Task.CompletedTask;
    }

    Task<RebalancePlan?> IRebalancePlanRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(_rebalancePlans.TryGetValue(id, out var plan) ? CopyOf(plan) : null);

    Task IRebalancePlanRepository.UpdateAsync(RebalancePlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);

        _rebalancePlans[plan.Id] = CopyOf(plan);
        return Task.CompletedTask;
    }

    /// <summary>Both halves of the real sweep: an unapplied plan goes when it expires, and an APPLIED one
    /// goes once its job is terminal and the plan is older than <see cref="RebalancePlan.AppliedRetention"/>.
    /// A plan whose job is still queued or running is never touched — the job re-reads it on every move.</summary>
    Task<int> IRebalancePlanRepository.DeleteExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var appliedCutoff = now - RebalancePlan.AppliedRetention;
        var expired = _rebalancePlans.Values
            .Where(p => p.AppliedJobId is null
                ? p.ExpiresAt <= now
                : p.CreatedAt <= appliedCutoff && IsTerminalJob(p.AppliedJobId))
            .Select(p => p.Id)
            .ToList();
        foreach (var id in expired)
        {
            _rebalancePlans.Remove(id);
        }

        return Task.FromResult(expired.Count);
    }

    private bool IsTerminalJob(string jobId) =>
        _jobs.TryGetValue(jobId, out var job) && JobStatus.IsTerminal(job.Status);

    private static RebalancePlan CopyOf(RebalancePlan plan) => new()
    {
        Id = plan.Id,
        Mode = plan.Mode,
        MovesJson = plan.MovesJson,
        CreatedAt = plan.CreatedAt,
        ExpiresAt = plan.ExpiresAt,
        AppliedJobId = plan.AppliedJobId,
    };

    // ---------------------------------------------------------------- IIndexSnapshotRepository

    Task IIndexSnapshotRepository.AddAsync(IndexSnapshot snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (!_partitions.ContainsKey(snapshot.PartitionId))
        {
            throw new InvalidOperationException(
                $"FK violation: index snapshot '{snapshot.Id}' references missing partition '{snapshot.PartitionId}' (index_snapshots.partition_id -> partitions.id).");
        }

        _indexSnapshots[snapshot.Id] = CopyOf(snapshot);
        return Task.CompletedTask;
    }

    Task<IReadOnlyList<IndexSnapshot>> IIndexSnapshotRepository.ListAsync(string? partitionId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IndexSnapshot>>(
        [
            .. _indexSnapshots.Values
                .Where(s => partitionId is null || string.Equals(s.PartitionId, partitionId, StringComparison.Ordinal))
                .OrderByDescending(s => s.CreatedAt)
                .ThenByDescending(s => s.Id, StringComparer.Ordinal)
                .Select(CopyOf),
        ]);

    Task IIndexSnapshotRepository.DeleteAsync(string id, CancellationToken ct)
    {
        _indexSnapshots.Remove(id);
        return Task.CompletedTask;
    }

    Task IIndexSnapshotRepository.DeleteByPartitionAsync(string partitionId, CancellationToken ct)
    {
        RemoveSnapshotsOfPartition(partitionId);
        return Task.CompletedTask;
    }

    /// <summary>Shared with <c>IPartitionRepository.DeleteAsync</c>, which cascades these rows the way the
    /// real foreign key does.</summary>
    private void RemoveSnapshotsOfPartition(string partitionId)
    {
        foreach (var id in _indexSnapshots.Values
                     .Where(s => string.Equals(s.PartitionId, partitionId, StringComparison.Ordinal))
                     .Select(s => s.Id)
                     .ToList())
        {
            _indexSnapshots.Remove(id);
        }
    }

    private static IndexSnapshot CopyOf(IndexSnapshot snapshot) => new()
    {
        Id = snapshot.Id,
        PartitionId = snapshot.PartitionId,
        Name = snapshot.Name,
        ProviderRef = snapshot.ProviderRef,
        Size = snapshot.Size,
        CreatedAt = snapshot.CreatedAt,
    };

    // ---------------------------------------------------------------- IBlobRepository (cont'd)

    async IAsyncEnumerable<Blob> IBlobRepository.StreamByPartitionAsync(
        string partitionId,
        string? afterId,
        [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var blob in OrderedBlobs(afterId).Where(b => string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal)))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return blob;
        }
    }

    async IAsyncEnumerable<Blob> IBlobRepository.StreamAllAsync(string? afterId, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var blob in OrderedBlobs(afterId))
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return blob;
        }
    }

    Task<Page<Blob>> IBlobRepository.ListByVerifyStatusAsync(
        IReadOnlyCollection<VerifyStatus> statuses,
        string? partitionId,
        string? cursor,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(statuses);

        var wanted = statuses.ToHashSet();
        var ordered = _blobs.Values
            .Where(b => wanted.Contains(b.VerifyStatus))
            .Where(b => partitionId is null || string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal))
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .ToList();

        return Task.FromResult(Paginate(ordered, b => b.Id, cursor, limit));
    }

    Task<IReadOnlyDictionary<VerifyStatus, int>> IBlobRepository.CountByVerifyStatusAsync(CancellationToken ct)
    {
        var counts = Enum.GetValues<VerifyStatus>().ToDictionary(status => status, _ => 0);
        foreach (var blob in _blobs.Values)
        {
            counts[blob.VerifyStatus]++;
        }

        return Task.FromResult<IReadOnlyDictionary<VerifyStatus, int>>(counts);
    }

    Task<long> IBlobRepository.SumSizeByPartitionAsync(string partitionId, CancellationToken ct) =>
        Task.FromResult(_blobs.Values
            .Where(b => string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal))
            .Sum(b => b.Size));

    Task<int> IBlobRepository.MarkUnseenMissingAsync(string partitionId, DateTimeOffset seenBefore, CancellationToken ct)
    {
        var unseen = _blobs.Values
            .Where(b => string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal))
            // Created after the walk began = never in its reach, whatever last_verified_at says.
            .Where(b => b.CreatedAt < seenBefore)
            .Where(b => b.LastVerifiedAt is null || b.LastVerifiedAt < seenBefore)
            .ToList();

        foreach (var blob in unseen)
        {
            blob.VerifyStatus = VerifyStatus.Missing;
            blob.VerifyDetail = "not found by rescan";
        }

        return Task.FromResult(unseen.Count);
    }

    /// <summary>The conditional verdict write, with the real repository's WHERE clause as an if: the row is
    /// stamped only while it is still the blob the caller verified, and a learned provider hash lands only on
    /// a row that has none.</summary>
    Task<bool> IBlobRepository.TryStampVerdictAsync(BlobVerdict verdict, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(verdict);

        BeforeBlobWrite?.Invoke(verdict.BlobId);

        if (!_blobs.TryGetValue(verdict.BlobId, out var blob)
            || !string.Equals(blob.PartitionId, verdict.PartitionId, StringComparison.Ordinal)
            || !string.Equals(blob.HolderNodeId, verdict.HolderNodeId, StringComparison.Ordinal)
            || !string.Equals(blob.ProviderRef, verdict.ProviderRef, StringComparison.Ordinal))
        {
            return Task.FromResult(false);
        }

        blob.VerifyStatus = verdict.Status;
        blob.VerifyDetail = verdict.Detail;
        blob.LastVerifiedAt = verdict.VerifiedAt;

        if (verdict.NewProviderRef is { } newRef)
        {
            blob.ProviderRef = newRef;
        }

        if (blob.ProviderHashKind is null && verdict.ProviderHashKind is { } kind)
        {
            blob.ProviderHashKind = kind;
            blob.ProviderHash = verdict.ProviderHash;
        }

        return Task.FromResult(true);
    }

    private IEnumerable<Blob> OrderedBlobs(string? afterId) =>
        _blobs.Values
            .Where(b => afterId is null || string.CompareOrdinal(b.Id, afterId) > 0)
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .ToList();
}

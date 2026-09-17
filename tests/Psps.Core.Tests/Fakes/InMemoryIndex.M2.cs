using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Placement;

namespace Psps.Core.Tests.Fakes;

/// <summary>M2 additions: <see cref="IReservationRepository"/>, <see cref="IPlacementRuleRepository"/>,
/// <see cref="IJobRepository"/>. Mirrors the real SQLite semantics: the capacity check in
/// <see cref="TryReserveAsync"/>, <see cref="Partition.ReservedBytes"/> maintenance, ordinal renumbering on
/// replace, and newest-first job paging. The reservations FK to partitions is enforced in the main file's
/// <c>IPartitionRepository.DeleteAsync</c>.</summary>
public sealed partial class InMemoryIndex
{
    private readonly Dictionary<string, Reservation> _reservations = new(StringComparer.Ordinal);
    private readonly List<PlacementRule> _placementRules = [];
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Reservation> Reservations => _reservations;

    /// <summary>Runs at the start of every <see cref="IReservationRepository.TryReserveAsync"/>, before the
    /// capacity check — the only way for a test to simulate losing the race for a partition's last free
    /// bytes, since placement and the reservation check otherwise read the very same objects.</summary>
    public Action<Reservation>? BeforeTryReserve { get; set; }

    // ---------------------------------------------------------------- IReservationRepository

    Task<bool> IReservationRepository.TryReserveAsync(Reservation r, long headroomBytes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(r);

        BeforeTryReserve?.Invoke(r);

        if (!_partitions.TryGetValue(r.PartitionId, out var partition))
        {
            return Task.FromResult(false);
        }

        // Same effective figure the real SQL computes: override ?? reported, clamped by any capacity shrink.
        var capacity = partition.EffectiveCapacityBytes();
        if (capacity is { } cap && cap - partition.UsedBytes - partition.ReservedBytes - headroomBytes < r.Bytes)
        {
            return Task.FromResult(false);
        }

        _reservations[r.Id] = r;
        partition.ReservedBytes += r.Bytes;
        SyncPartitionCounters(partition);
        return Task.FromResult(true);
    }

    Task IReservationRepository.ReleaseAsync(string reservationId, CancellationToken ct)
    {
        if (!_reservations.Remove(reservationId, out var reservation))
        {
            return Task.CompletedTask;
        }

        if (_partitions.TryGetValue(reservation.PartitionId, out var partition))
        {
            partition.ReservedBytes = Math.Max(0, partition.ReservedBytes - reservation.Bytes);
            SyncPartitionCounters(partition);
        }

        return Task.CompletedTask;
    }

    Task<IReadOnlyList<Reservation>> IReservationRepository.GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Reservation>>([.. _reservations.Values]);

    Task<int> IReservationRepository.DeleteWhereAsync(string ownerKind, CancellationToken ct)
    {
        var toRemove = _reservations.Values
            .Where(r => string.Equals(r.OwnerKind, ownerKind, StringComparison.Ordinal))
            .Select(r => r.Id)
            .ToList();

        foreach (var id in toRemove)
        {
            _reservations.Remove(id);
        }

        return Task.FromResult(toRemove.Count);
    }

    Task IReservationRepository.RecomputeReservedBytesAsync(CancellationToken ct)
    {
        foreach (var partition in _partitions.Values)
        {
            partition.ReservedBytes = _reservations.Values
                .Where(r => string.Equals(r.PartitionId, partition.Id, StringComparison.Ordinal))
                .Sum(r => r.Bytes);
            SyncPartitionCounters(partition);
        }

        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- IPlacementRuleRepository

    Task<IReadOnlyList<PlacementRule>> IPlacementRuleRepository.GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PlacementRule>>([.. _placementRules.OrderBy(r => r.Ordinal)]);

    Task IPlacementRuleRepository.ReplaceAllAsync(IReadOnlyList<PlacementRule> rules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var replacement = rules
            .Select((rule, index) => rule with
            {
                Id = string.IsNullOrEmpty(rule.Id) ? Id.New(Id.Rule) : rule.Id,
                Ordinal = index,
            })
            .ToList();

        _placementRules.Clear();
        _placementRules.AddRange(replacement);
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- IJobRepository

    /// <summary>A COPY, like the real repository's <c>AsNoTracking</c> read: a caller that mutates what it
    /// got back changes nothing until it calls <c>UpdateAsync</c>, so a lost read-modify-write race is
    /// expressible in a test instead of being hidden by a shared object.</summary>
    Task<Job?> IJobRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(_jobs.TryGetValue(id, out var job) ? CopyOf(job) : null);

    Task IJobRepository.AddAsync(Job job, CancellationToken ct)
    {
        if (_jobs.ContainsKey(job.Id))
        {
            throw new AlreadyExistsException($"Job '{job.Id}' already exists.");
        }

        _jobs[job.Id] = CopyOf(job);
        return Task.CompletedTask;
    }

    Task IJobRepository.UpdateAsync(Job job, CancellationToken ct)
    {
        _jobs[job.Id] = CopyOf(job);
        return Task.CompletedTask;
    }

    /// <summary>The narrow `UPDATE … SET progress_json, checkpoint_json` the real repository runs: it touches
    /// the STORED row's two columns and leaves every other one — <c>cancel_requested</c> above all — exactly
    /// as whatever else wrote it last.</summary>
    Task IJobRepository.UpdateProgressAsync(string id, string? progressJson, string? checkpointJson, CancellationToken ct)
    {
        if (_jobs.TryGetValue(id, out var stored))
        {
            stored.ProgressJson = progressJson;
            stored.CheckpointJson = checkpointJson;
        }

        return Task.CompletedTask;
    }

    internal static Job CopyOf(Job job) => new()
    {
        Id = job.Id,
        Kind = job.Kind,
        Status = job.Status,
        ParamsJson = job.ParamsJson,
        ProgressJson = job.ProgressJson,
        CheckpointJson = job.CheckpointJson,
        Error = job.Error,
        ResultJson = job.ResultJson,
        PartitionIdsJson = job.PartitionIdsJson,
        LockedPrefixesJson = job.LockedPrefixesJson,
        CreatedAt = job.CreatedAt,
        StartedAt = job.StartedAt,
        FinishedAt = job.FinishedAt,
        CancelRequested = job.CancelRequested,
    };

    Task<Page<Job>> IJobRepository.ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct)
    {
        IEnumerable<Job> query = _jobs.Values;
        if (status is not null)
        {
            query = query.Where(j => string.Equals(j.Status, status, StringComparison.Ordinal));
        }

        if (kind is not null)
        {
            query = query.Where(j => string.Equals(j.Kind, kind, StringComparison.Ordinal));
        }

        var ordered = query
            .OrderByDescending(j => j.CreatedAt)
            .ThenByDescending(j => j.Id, StringComparer.Ordinal)
            .ToList();

        var startIndex = 0;
        if (!string.IsNullOrEmpty(cursor))
        {
            var lastId = DecodeCursor(cursor);
            var lastIndex = ordered.FindIndex(j => string.Equals(j.Id, lastId, StringComparison.Ordinal));
            startIndex = lastIndex < 0 ? ordered.Count : lastIndex + 1;
        }

        var page = ordered.Skip(startIndex).Take(limit).Select(CopyOf).ToList();
        var nextCursor = startIndex + page.Count < ordered.Count ? EncodeCursor(page[^1].Id) : null;
        return Task.FromResult(new Page<Job>(page, nextCursor));
    }
}

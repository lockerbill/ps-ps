using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;

namespace Psps.Core.Tests.Fakes;

/// <summary>M6 additions: the <see cref="IJobRepository"/> queries the dispatcher and the write-path lock
/// guard need, plus <see cref="IReservationRepository.DeleteJobOrphansAsync"/>. The job store itself lives in
/// <c>InMemoryIndex.M2.cs</c> with the rest of the M2 tables.</summary>
public sealed partial class InMemoryIndex
{
    public IReadOnlyDictionary<string, Job> Jobs => _jobs;

    // ---------------------------------------------------------------- IJobRepository (cont'd)

    Task<IReadOnlyList<Job>> IJobRepository.ListActiveAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Job>>(
            [.. ActiveJobs().OrderBy(j => j.CreatedAt).ThenBy(j => j.Id, StringComparer.Ordinal).Select(CopyOf)]);

    Task<IReadOnlyList<Job>> IJobRepository.ListRunningAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Job>>(
        [
            .. _jobs.Values
                .Where(j => string.Equals(j.Status, JobStatus.Running, StringComparison.Ordinal))
                .OrderBy(j => j.CreatedAt)
                .ThenBy(j => j.Id, StringComparer.Ordinal)
                .Select(CopyOf),
        ]);

    Task<int> IJobRepository.CountActiveByKindAsync(string kind, CancellationToken ct) =>
        Task.FromResult(ActiveJobs().Count(j => string.Equals(j.Kind, kind, StringComparison.Ordinal)));

    Task<IReadOnlyList<JobCount>> IJobRepository.CountByKindAndStatusAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<JobCount>>(
        [
            .. _jobs.Values
                .GroupBy(j => (j.Kind, j.Status))
                .Select(g => new JobCount(g.Key.Kind, g.Key.Status, g.Count())),
        ]);

    /// <summary>The conditional transition. The fake has no transactions, but every caller reaches it on one
    /// thread at a time through this dictionary, so checking the STORED status (never the caller's copy) is
    /// exactly the guarantee the SQLite implementation buys with <c>BEGIN IMMEDIATE</c>.</summary>
    Task<Job?> IJobRepository.TryTransitionAsync(string id, string fromStatus, string toStatus, Action<Job>? mutate, CancellationToken ct)
    {
        if (!_jobs.TryGetValue(id, out var stored) || !string.Equals(stored.Status, fromStatus, StringComparison.Ordinal))
        {
            return Task.FromResult<Job?>(null);
        }

        mutate?.Invoke(stored);
        stored.Status = toStatus;
        return Task.FromResult<Job?>(CopyOf(stored));
    }

    // ---------------------------------------------------------------- IReservationRepository (cont'd)

    Task<int> IReservationRepository.DeleteJobOrphansAsync(CancellationToken ct)
    {
        var active = ActiveJobs().Select(j => j.Id).ToHashSet(StringComparer.Ordinal);
        var toRemove = _reservations.Values
            .Where(r => string.Equals(r.OwnerKind, "job", StringComparison.Ordinal)
                        && (r.OwnerId is null || !active.Contains(r.OwnerId)))
            .Select(r => r.Id)
            .ToList();

        foreach (var id in toRemove)
        {
            _reservations.Remove(id);
        }

        return Task.FromResult(toRemove.Count);
    }

    private IEnumerable<Job> ActiveJobs() => _jobs.Values.Where(j => JobStatus.IsActive(j.Status));
}

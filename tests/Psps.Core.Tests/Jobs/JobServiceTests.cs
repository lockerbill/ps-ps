using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary><see cref="JobService"/> — enqueue (including the singleton rule), cancel, list and the write-path
/// lock guard (task-2-brief.md step 1; FS §16, §3.3).</summary>
public sealed class JobServiceTests
{
    private sealed record MoveParams(string From, string To);

    private static EnqueueJob Request(
        string kind = JobKinds.FolderMove,
        object? parameters = null,
        IReadOnlyList<string>? partitionIds = null,
        IReadOnlyList<string>? lockedPrefixes = null) =>
        new(
            kind,
            parameters ?? new MoveParams("/a", "/b"),
            partitionIds ?? [],
            [.. (lockedPrefixes ?? []).Select(VirtualPath.Parse)]);

    [Fact]
    public async Task EnqueueAsync_queues_the_job_and_serialises_params_partitions_and_locks()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var job = await harness.Jobs.EnqueueAsync(
            Request(parameters: new MoveParams("/photos", "/archive"), partitionIds: ["p_1", "p_2"], lockedPrefixes: ["/photos", "/archive"]),
            ct);

        job.Id.Should().StartWith("j_");
        job.Kind.Should().Be(JobKinds.FolderMove);
        job.Status.Should().Be(JobStatus.Queued);
        job.CreatedAt.Should().Be(harness.Clock.UtcNow);
        job.StartedAt.Should().BeNull();
        job.FinishedAt.Should().BeNull();
        job.ProgressJson.Should().BeNull();
        job.CheckpointJson.Should().BeNull();
        job.CancelRequested.Should().BeFalse();

        JsonSerializer.Deserialize<MoveParams>(job.ParamsJson).Should().Be(new MoveParams("/photos", "/archive"));
        JsonSerializer.Deserialize<string[]>(job.PartitionIdsJson).Should().BeEquivalentTo("p_1", "p_2");
        JsonSerializer.Deserialize<string[]>(job.LockedPrefixesJson).Should().BeEquivalentTo("/photos", "/archive");

        var stored = await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, ct);
        stored.Should().NotBeNull();
    }

    [Fact]
    public async Task EnqueueAsync_signals_the_dispatcher()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        await harness.Jobs.EnqueueAsync(Request(), ct);

        // The signal is already raised, so a wait with a long timeout returns immediately.
        var wait = harness.Signal.WaitAsync(TimeSpan.FromSeconds(30), ct);
        await wait.WaitAsync(TimeSpan.FromSeconds(5), ct);
        wait.IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task EnqueueAsync_refuses_a_second_job_of_a_singleton_kind()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        await harness.Jobs.EnqueueAsync(Request(JobKinds.TrashPurge), ct);

        var act = () => harness.Jobs.EnqueueAsync(Request(JobKinds.TrashPurge), ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task EnqueueAsync_allows_a_singleton_kind_again_once_the_first_has_finished()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var first = await harness.Jobs.EnqueueAsync(Request(JobKinds.TrashPurge), ct);
        first.Status = JobStatus.Succeeded;
        await ((IJobRepository)harness.Index).UpdateAsync(first, ct);

        var second = await harness.Jobs.EnqueueAsync(Request(JobKinds.TrashPurge), ct);

        second.Status.Should().Be(JobStatus.Queued);
    }

    [Fact]
    public async Task EnqueueAsync_allows_two_jobs_of_a_non_singleton_kind()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        await harness.Jobs.EnqueueAsync(Request(), ct);
        var second = await harness.Jobs.EnqueueAsync(Request(), ct);

        second.Status.Should().Be(JobStatus.Queued);
    }

    [Fact]
    public async Task GetAsync_throws_NotFound_for_an_unknown_id()
    {
        using var harness = new ServiceTestHarness();

        var act = () => harness.Jobs.GetAsync("j_nope", TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task CancelAsync_on_a_queued_job_cancels_it_immediately()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(), ct);

        var cancelled = await harness.Jobs.CancelAsync(job.Id, ct);

        cancelled.Status.Should().Be(JobStatus.Cancelled);
        cancelled.FinishedAt.Should().Be(harness.Clock.UtcNow);
        cancelled.CancelRequested.Should().BeTrue();
    }

    [Fact]
    public async Task CancelAsync_on_a_running_job_only_requests_cancellation()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        job.Status = JobStatus.Running;
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        var requested = await harness.Jobs.CancelAsync(job.Id, ct);

        requested.Status.Should().Be(JobStatus.Running);
        requested.CancelRequested.Should().BeTrue();
        requested.FinishedAt.Should().BeNull();
    }

    [Fact]
    public async Task CancelAsync_on_a_finished_job_conflicts()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        job.Status = JobStatus.Succeeded;
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        var act = () => harness.Jobs.CancelAsync(job.Id, ct);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public async Task ListAsync_filters_by_status_and_kind_newest_first_and_round_trips_its_cursor()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var first = await harness.Jobs.EnqueueAsync(Request(JobKinds.FolderMove), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await harness.Jobs.EnqueueAsync(Request(JobKinds.FolderMove), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var other = await harness.Jobs.EnqueueAsync(Request(JobKinds.FolderCopy), ct);
        other.Status = JobStatus.Succeeded;
        await ((IJobRepository)harness.Index).UpdateAsync(other, ct);

        var byKind = await harness.Jobs.ListAsync(null, JobKinds.FolderMove, null, 10, ct);
        byKind.Items.Select(j => j.Id).Should().Equal(second.Id, first.Id);

        var byStatus = await harness.Jobs.ListAsync(JobStatus.Succeeded, null, null, 10, ct);
        byStatus.Items.Select(j => j.Id).Should().Equal(other.Id);

        var page1 = await harness.Jobs.ListAsync(null, JobKinds.FolderMove, null, 1, ct);
        page1.Items.Select(j => j.Id).Should().Equal(second.Id);
        page1.NextCursor.Should().NotBeNull();

        var page2 = await harness.Jobs.ListAsync(null, JobKinds.FolderMove, page1.NextCursor, 1, ct);
        page2.Items.Select(j => j.Id).Should().Equal(first.Id);
    }

    [Theory]
    [InlineData("/vol")]
    [InlineData("/vol/b/c")]
    [InlineData("/vol/b/c/d")]
    public async Task EnsureNotLockedAsync_refuses_a_path_at_under_or_above_a_locked_prefix(string lockedPrefix)
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: [lockedPrefix]), ct);

        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b/c"), ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task EnsureNotLockedAsync_allows_a_sibling_path()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol/b/c"]), ct);

        await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/x"), ct);
    }

    [Fact]
    public async Task EnsureNotLockedAsync_ignores_a_lock_held_by_a_finished_job()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol"]), ct);
        job.Status = JobStatus.Cancelled;
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b/c"), ct);
    }

    [Fact]
    public async Task EnsureNotLockedAsync_refuses_while_the_locking_job_runs()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol"]), ct);
        job.Status = JobStatus.Running;
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b"), ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task EnsureNotLockedAsync_names_the_offending_job_without_leaking_anything_else()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol"]), ct);

        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b"), ct);

        (await act.Should().ThrowAsync<JobConflictException>()).Which.Message.Should().Contain(job.Id);
    }

    [Fact]
    public async Task Job_ids_use_the_job_prefix()
    {
        using var harness = new ServiceTestHarness();
        var job = await harness.Jobs.EnqueueAsync(Request(), TestContext.Current.CancellationToken);

        job.Id.Should().StartWith(Id.Job + "_");
        ((Job)job).Should().NotBeNull();
    }

    [Fact]
    public async Task Singleton_kinds_come_from_JobKinds_alone()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        JobKinds.Singletons.Should().BeEquivalentTo(
            [JobKinds.TrashPurge, JobKinds.UploadCleanup, JobKinds.Drain, JobKinds.Rebalance, JobKinds.Scrub, JobKinds.IndexSnapshot]);

        // A kind outside that set is never refused, however many are already queued.
        await harness.Jobs.EnqueueAsync(Request(JobKinds.FolderDelete), ct);
        await harness.Jobs.EnqueueAsync(Request(JobKinds.FolderDelete), ct);
    }

    [Fact]
    public async Task EnsureNotLockedAsync_compares_whole_segments_so_a_sibling_by_prefix_is_writable()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol/b"]), ct);

        await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/bc"), ct);
        await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/bc/d"), ct);

        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b/c"), ct);
        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task EnsureNotLockedAsync_ignores_the_locks_of_the_job_running_on_this_scope()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var mine = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol"]), ct);
        var theirs = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/other"]), ct);

        harness.CurrentJob.Job = mine;

        // Its own lock does not refuse it...
        await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b"), ct);

        // ...but another job's still does.
        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/other/b"), ct);
        (await act.Should().ThrowAsync<JobConflictException>()).Which.Message.Should().Contain(theirs.Id);
    }

    /// <summary>The race the conditional transition exists for: the dispatcher claims the row between the
    /// cancel's read and its write. The cancel must NOT stamp `cancelled` over a job whose handler is already
    /// running — that would release its path locks under it and leave the runner to flip the row to
    /// `succeeded` afterwards.</summary>
    [Fact]
    public async Task CancelAsync_that_loses_the_start_race_only_requests_cancellation()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        var job = await harness.Jobs.EnqueueAsync(Request(lockedPrefixes: ["/vol"]), ct);

        var repository = (IJobRepository)harness.Index;
        var startedAt = harness.Clock.UtcNow;
        var hooked = new HookedJobRepository(
            repository,
            () => repository
                .TryTransitionAsync(job.Id, JobStatus.Queued, JobStatus.Running, j => j.StartedAt = startedAt, CancellationToken.None)
                .GetAwaiter()
                .GetResult());
        var service = new JobService(hooked, harness.Clock, harness.Signal, harness.CurrentJob);

        var cancelled = await service.CancelAsync(job.Id, ct);

        cancelled.Status.Should().Be(JobStatus.Running);
        cancelled.CancelRequested.Should().BeTrue();
        cancelled.FinishedAt.Should().BeNull();

        var stored = await repository.GetByIdAsync(job.Id, ct);
        stored!.Status.Should().Be(JobStatus.Running);
        stored.CancelRequested.Should().BeTrue();
        stored.StartedAt.Should().NotBeNull();

        // The handler is still running, so its locks are still held.
        var act = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/vol/b"), ct);
        await act.Should().ThrowAsync<JobConflictException>();
    }

    /// <summary>Runs <paramref name="onFirstGet"/> exactly once, right after the first read — the seam a test
    /// needs to drop another writer in between a read-modify-write's two halves.</summary>
    private sealed class HookedJobRepository(IJobRepository inner, Action onFirstGet) : IJobRepository
    {
        private int _gets;

        public async Task<Job?> GetByIdAsync(string id, CancellationToken ct)
        {
            var job = await inner.GetByIdAsync(id, ct);
            if (Interlocked.Increment(ref _gets) == 1)
            {
                onFirstGet();
            }

            return job;
        }

        public Task AddAsync(Job job, CancellationToken ct) => inner.AddAsync(job, ct);

        public Task UpdateAsync(Job job, CancellationToken ct) => inner.UpdateAsync(job, ct);

        public Task UpdateProgressAsync(string id, string? progressJson, string? checkpointJson, CancellationToken ct) =>
            inner.UpdateProgressAsync(id, progressJson, checkpointJson, ct);

        public Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct) =>
            inner.ListAsync(status, kind, cursor, limit, ct);

        public Task<IReadOnlyList<Job>> ListActiveAsync(CancellationToken ct) => inner.ListActiveAsync(ct);

        public Task<IReadOnlyList<Job>> ListRunningAsync(CancellationToken ct) => inner.ListRunningAsync(ct);

        public Task<int> CountActiveByKindAsync(string kind, CancellationToken ct) => inner.CountActiveByKindAsync(kind, ct);

        public Task<IReadOnlyList<JobCount>> CountByKindAndStatusAsync(CancellationToken ct) => inner.CountByKindAndStatusAsync(ct);

        public Task<Job?> TryTransitionAsync(string id, string fromStatus, string toStatus, Action<Job>? mutate, CancellationToken ct) =>
            inner.TryTransitionAsync(id, fromStatus, toStatus, mutate, ct);
    }
}

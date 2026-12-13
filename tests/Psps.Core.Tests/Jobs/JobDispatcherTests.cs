using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary><see cref="JobDispatcher"/> — concurrency cap, per-partition exclusivity, singletons, failure,
/// cancellation, checkpoint/resume and startup recovery (task-2-brief.md step 3; DS §8.9).</summary>
public sealed class JobDispatcherTests
{
    private const string Kind = "test-job";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private sealed record Checkpoint(int LastIndex);

    private static EnqueueJob Request(IReadOnlyList<string>? partitionIds = null, string kind = Kind) =>
        new(kind, new { }, partitionIds ?? [], []);

    /// <summary>Polls the row until <paramref name="predicate"/> holds — the dispatcher runs its handlers on
    /// their own tasks, so "has it finished yet" is never knowable synchronously.</summary>
    private static async Task<Job> WaitForAsync(ServiceTestHarness harness, string id, Func<Job, bool> predicate, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (DateTime.UtcNow < deadline)
        {
            var job = await ((IJobRepository)harness.Index).GetByIdAsync(id, ct);
            if (job is not null && predicate(job))
            {
                return job;
            }

            await Task.Delay(10, ct);
        }

        throw new TimeoutException($"Job '{id}' never reached the expected state.");
    }

    [Fact]
    public async Task RunOnceAsync_starts_up_to_maxConcurrent_jobs_and_leaves_the_rest_queued()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Settings.Current.Jobs.MaxConcurrent = 2;

        var gate = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => gate.Task));

        var first = await harness.Jobs.EnqueueAsync(Request(), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await harness.Jobs.EnqueueAsync(Request(), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var third = await harness.Jobs.EnqueueAsync(Request(), ct);

        await harness.Dispatcher.RunOnceAsync(ct);

        (await WaitForAsync(harness, first.Id, j => j.Status == JobStatus.Running, ct)).StartedAt.Should().NotBeNull();
        await WaitForAsync(harness, second.Id, j => j.Status == JobStatus.Running, ct);
        (await ((IJobRepository)harness.Index).GetByIdAsync(third.Id, ct))!.Status.Should().Be(JobStatus.Queued);

        // A second poll changes nothing while the cap is full.
        await harness.Dispatcher.RunOnceAsync(ct);
        (await ((IJobRepository)harness.Index).GetByIdAsync(third.Id, ct))!.Status.Should().Be(JobStatus.Queued);

        gate.SetResult();
        await harness.Dispatcher.DrainAsync();

        await harness.Dispatcher.RunOnceAsync(ct);
        await WaitForAsync(harness, third.Id, j => j.Status == JobStatus.Succeeded, ct);
    }

    [Fact]
    public async Task RunOnceAsync_never_runs_two_jobs_that_share_a_partition()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var gate = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => gate.Task));

        var first = await harness.Jobs.EnqueueAsync(Request(["p_1"]), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = await harness.Jobs.EnqueueAsync(Request(["p_1", "p_2"]), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var elsewhere = await harness.Jobs.EnqueueAsync(Request(["p_3"]), ct);

        await harness.Dispatcher.RunOnceAsync(ct);

        await WaitForAsync(harness, first.Id, j => j.Status == JobStatus.Running, ct);
        await WaitForAsync(harness, elsewhere.Id, j => j.Status == JobStatus.Running, ct);
        (await ((IJobRepository)harness.Index).GetByIdAsync(second.Id, ct))!.Status.Should().Be(JobStatus.Queued);

        gate.SetResult();
        await harness.Dispatcher.DrainAsync();
    }

    /// <summary>The singleton set is <see cref="JobKinds.Singletons"/> and nothing else — the same set that
    /// stops a second one being enqueued. The second row here is written straight to the index, because
    /// <c>EnqueueAsync</c> would (correctly) refuse it.</summary>
    [Fact]
    public async Task RunOnceAsync_runs_one_job_of_a_singleton_kind_at_a_time()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var gate = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(JobKinds.TrashPurge, (_, _) => gate.Task));

        var first = await harness.Jobs.EnqueueAsync(Request(kind: JobKinds.TrashPurge), ct);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var second = new Job
        {
            Id = Id.New(Id.Job),
            Kind = JobKinds.TrashPurge,
            Status = JobStatus.Queued,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = harness.Clock.UtcNow,
        };
        await ((IJobRepository)harness.Index).AddAsync(second, ct);

        await harness.Dispatcher.RunOnceAsync(ct);

        await WaitForAsync(harness, first.Id, j => j.Status == JobStatus.Running, ct);
        (await ((IJobRepository)harness.Index).GetByIdAsync(second.Id, ct))!.Status.Should().Be(JobStatus.Queued);

        gate.SetResult();
        await harness.Dispatcher.DrainAsync();
    }

    [Fact]
    public async Task A_handler_that_throws_fails_the_job_with_its_message()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => throw new InvalidOperationException("the provider said no")));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        await harness.Dispatcher.RunOnceAsync(ct);

        var failed = await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Failed, ct);
        failed.Error.Should().Be("the provider said no");
        failed.Error.Should().NotContain("   at ");
        failed.FinishedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task A_kind_with_no_handler_fails_the_job()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var job = await harness.Jobs.EnqueueAsync(Request(kind: "nobody-implements-this"), ct);
        await harness.Dispatcher.RunOnceAsync(ct);

        var failed = await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Failed, ct);
        failed.Error.Should().Contain("no handler for kind");
    }

    [Fact]
    public async Task A_handler_that_stops_after_a_cancel_request_ends_cancelled()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(Kind, async (jobCtx, innerCt) =>
        {
            entered.TrySetResult();
            await release.Task;

            if (await jobCtx.IsCancelRequestedAsync(innerCt))
            {
                throw new OperationCanceledException();
            }
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        await harness.Dispatcher.RunOnceAsync(ct);
        await entered.Task.WaitAsync(Timeout, ct);

        await harness.Jobs.CancelAsync(job.Id, ct);
        release.SetResult();

        var cancelled = await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Cancelled, ct);
        cancelled.CancelRequested.Should().BeTrue();
        cancelled.FinishedAt.Should().NotBeNull();
    }

    /// <summary>A stray <see cref="OperationCanceledException"/> — a token of the handler's own, an HTTP
    /// client timeout — is a FAILURE. Leaving it `running` would wedge a maxConcurrent slot until the next
    /// restart.</summary>
    [Fact]
    public async Task A_handler_cancelled_by_neither_shutdown_nor_a_request_fails_the_job()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => throw new OperationCanceledException("an inner token fired")));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        await harness.Dispatcher.RunOnceAsync(ct);

        var failed = await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Failed, ct);
        failed.Error.Should().Be("an inner token fired");
        failed.FinishedAt.Should().NotBeNull();
    }

    /// <summary>Host shutdown is the one case that must NOT be a terminal state: the row stays `running` so
    /// startup recovery re-queues it from its checkpoint.</summary>
    [Fact]
    public async Task A_handler_stopped_by_host_shutdown_leaves_the_job_running_for_recovery()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        using var shutdown = new CancellationTokenSource();

        var entered = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(Kind, async (_, innerCt) =>
        {
            entered.TrySetResult();
            await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, innerCt);
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        await harness.Dispatcher.RunOnceAsync(shutdown.Token);
        await entered.Task.WaitAsync(Timeout, ct);

        await shutdown.CancelAsync();
        await harness.Dispatcher.DrainAsync();

        var stored = (await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, ct))!;
        stored.Status.Should().Be(JobStatus.Running);
        stored.Error.Should().BeNull();
    }

    /// <summary>A handler must not be refused by the locks of its own job (the Task 5 seam): the dispatcher
    /// stamps the scope's <c>CurrentJob</c> before <c>RunAsync</c>.</summary>
    [Fact]
    public async Task The_running_job_is_stamped_on_its_scope_so_its_own_locks_do_not_refuse_it()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        Exception? failure = null;
        harness.Handlers.Add(new FakeJobHandler(Kind, async (jobCtx, innerCt) =>
        {
            try
            {
                await harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse("/photos/a"), innerCt);
            }
            catch (Exception ex)
            {
                failure = ex;
                throw;
            }

            harness.CurrentJob.Job!.Id.Should().Be(jobCtx.Job.Id);
        }));

        var job = await harness.Jobs.EnqueueAsync(
            new EnqueueJob(Kind, new { }, [], [VirtualPath.Parse("/photos")]),
            ct);

        await harness.Dispatcher.RunOnceAsync(ct);

        await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Succeeded, ct);
        failure.Should().BeNull();
    }

    [Fact]
    public async Task A_checkpoint_is_readable_by_the_next_run_of_the_same_job()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var seen = new List<Checkpoint?>();
        var failNext = true;
        harness.Handlers.Add(new FakeJobHandler(Kind, async (jobCtx, innerCt) =>
        {
            var checkpoint = jobCtx.Checkpoint<Checkpoint>();
            seen.Add(checkpoint);

            await jobCtx.CheckpointAsync(new Checkpoint((checkpoint?.LastIndex ?? 0) + 1), new JobProgress(1, 2, 10, 20, "item-1"), innerCt);

            if (failNext)
            {
                failNext = false;
                throw new InvalidOperationException("stopped half way");
            }
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        await harness.Dispatcher.RunOnceAsync(ct);
        var failed = await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Failed, ct);
        failed.CheckpointJson.Should().Contain("1");
        failed.ProgressJson.Should().Contain("item-1");

        // Re-queue it the way startup recovery would, then let it resume.
        failed.Status = JobStatus.Queued;
        await ((IJobRepository)harness.Index).UpdateAsync(failed, ct);
        await harness.Dispatcher.RunOnceAsync(ct);
        await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Succeeded, ct);

        seen.Should().Equal(null, new Checkpoint(1));
    }

    [Fact]
    public async Task RecoverAfterRestartAsync_requeues_running_jobs_and_keeps_their_checkpoints()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        job.Status = JobStatus.Running;
        job.CheckpointJson = """{"lastIndex":7}""";
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        await harness.Dispatcher.RecoverAfterRestartAsync(ct);

        var recovered = (await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, ct))!;
        recovered.Status.Should().Be(JobStatus.Queued);
        recovered.CheckpointJson.Should().Be("""{"lastIndex":7}""");
    }

    [Fact]
    public async Task RunOnceAsync_swallows_a_repository_failure()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => Task.CompletedTask));

        // A locked prefix that is not a path at all is the kind of malformed row a dispatcher must survive.
        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        job.PartitionIdsJson = "not json";
        job.LockedPrefixesJson = "not json";
        await ((IJobRepository)harness.Index).UpdateAsync(job, ct);

        await harness.Dispatcher.RunOnceAsync(ct);

        await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Succeeded, ct);
    }

    [Fact]
    public async Task The_handler_sees_its_params_and_the_clock()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;

        DateTimeOffset? seenNow = null;
        string? seenPath = null;
        harness.Handlers.Add(new FakeJobHandler(Kind, (jobCtx, _) =>
        {
            seenNow = jobCtx.Now;
            seenPath = jobCtx.Params<Dictionary<string, string>>()?["path"];
            return Task.CompletedTask;
        }));

        var job = await harness.Jobs.EnqueueAsync(
            new EnqueueJob(Kind, new Dictionary<string, string> { ["path"] = "/photos" }, [], [VirtualPath.Parse("/photos")]),
            ct);

        await harness.Dispatcher.RunOnceAsync(ct);
        await WaitForAsync(harness, job.Id, j => j.Status == JobStatus.Succeeded, ct);

        seenNow.Should().Be(harness.Clock.UtcNow);
        seenPath.Should().Be("/photos");
    }
}

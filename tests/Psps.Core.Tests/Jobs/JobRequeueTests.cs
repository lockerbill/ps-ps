using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary><c>POST /v1/jobs/{id}/requeue</c>'s service half (FS §16). FS §16 has always said the way to
/// finish an unfinished folder job is to re-queue it — it resumes from its checkpoint, skips what it already
/// did and completes — and until M8 there was no way to ask for that. A requeue is therefore not a retry
/// from the start: <c>checkpoint_json</c> is exactly what it keeps.</summary>
public sealed class JobRequeueTests
{
    private const string Kind = "test-job";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static EnqueueJob Request(string kind = Kind) => new(kind, new { }, [], []);

    [Fact]
    public async Task A_failed_job_is_requeued_and_resumes_from_its_checkpoint()
    {
        using var harness = new ServiceTestHarness();
        var seen = new List<int>();
        var failOnce = true;

        // Six items, checkpointing after each. The first run dies on item 3; the second must start at 3.
        harness.Handlers.Add(new FakeJobHandler(Kind, async (jobCtx, innerCt) =>
        {
            var from = jobCtx.Checkpoint<Checkpoint>()?.Next ?? 0;
            for (var i = from; i < 6; i++)
            {
                if (i == 3 && failOnce)
                {
                    failOnce = false;
                    throw new InvalidOperationException("the provider said no");
                }

                seen.Add(i);
                await jobCtx.CheckpointAsync(new Checkpoint(i + 1), new JobProgress(i + 1, 6, 0, 0, null), innerCt);
            }
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), Ct);
        var failed = await harness.RunJobToCompletionAsync(job.Id, Ct);
        failed.Status.Should().Be(JobStatus.Failed);
        failed.Error.Should().Be("the provider said no");

        var requeued = await harness.Jobs.RequeueAsync(job.Id, Ct);

        requeued.Status.Should().Be(JobStatus.Queued);
        requeued.Error.Should().BeNull();
        requeued.FinishedAt.Should().BeNull();
        requeued.CheckpointJson.Should().Contain("3", "a requeue resumes, it does not restart");

        var succeeded = await harness.RunJobToCompletionAsync(job.Id, Ct);

        succeeded.Status.Should().Be(JobStatus.Succeeded);
        // Every item ran exactly once across the two runs: item 3 was never done before the failure, and
        // items 0-2 were not done again after it.
        seen.Should().Equal(0, 1, 2, 3, 4, 5);
    }

    [Fact]
    public async Task A_cancelled_job_is_requeued_with_the_cancel_flag_cleared()
    {
        using var harness = new ServiceTestHarness();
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

        var job = await harness.Jobs.EnqueueAsync(Request(), Ct);
        await harness.Dispatcher.RunOnceAsync(Ct);
        await entered.Task.WaitAsync(Timeout, Ct);
        await harness.Jobs.CancelAsync(job.Id, Ct);
        release.SetResult();
        await harness.Dispatcher.DrainAsync();

        var requeued = await harness.Jobs.RequeueAsync(job.Id, Ct);

        requeued.Status.Should().Be(JobStatus.Queued);
        requeued.CancelRequested.Should().BeFalse("a job that is queued again is not still being cancelled");

        var stored = await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, Ct);
        stored!.CancelRequested.Should().BeFalse();
        stored.FinishedAt.Should().BeNull();
    }

    [Theory]
    [InlineData(JobStatus.Succeeded)]
    [InlineData(JobStatus.Queued)]
    public async Task A_job_that_did_not_fail_or_cancel_cannot_be_requeued(string status)
    {
        using var harness = new ServiceTestHarness();
        var job = await harness.Jobs.EnqueueAsync(Request(), Ct);
        job.Status = status;
        await ((IJobRepository)harness.Index).UpdateAsync(job, Ct);

        var act = () => harness.Jobs.RequeueAsync(job.Id, Ct);

        (await act.Should().ThrowAsync<ConflictException>()).Which.Message.Should().Contain(status);
    }

    [Fact]
    public async Task A_running_job_cannot_be_requeued()
    {
        using var harness = new ServiceTestHarness();
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        harness.Handlers.Add(new FakeJobHandler(Kind, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), Ct);
        await harness.Dispatcher.RunOnceAsync(Ct);
        await entered.Task.WaitAsync(Timeout, Ct);

        var act = () => harness.Jobs.RequeueAsync(job.Id, Ct);
        await act.Should().ThrowAsync<ConflictException>();

        release.SetResult();
        await harness.Dispatcher.DrainAsync();
    }

    [Fact]
    public async Task Requeueing_an_unknown_job_is_a_not_found()
    {
        using var harness = new ServiceTestHarness();

        var act = () => harness.Jobs.RequeueAsync("j_01JNOTHERE", Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    /// <summary>The singleton rule is a property of the KIND, not of one request (DS §8.9), so it applies to
    /// a requeue exactly as it applies to an enqueue: putting a failed scrub back in the queue while another
    /// scrub is already running would give the table two of them.</summary>
    [Fact]
    public async Task Requeueing_a_singleton_kind_while_one_is_active_is_a_conflict()
    {
        using var harness = new ServiceTestHarness();
        var failed = await harness.Jobs.EnqueueAsync(Request(JobKinds.Scrub), Ct);
        failed.Status = JobStatus.Failed;
        failed.FinishedAt = harness.Clock.UtcNow;
        await ((IJobRepository)harness.Index).UpdateAsync(failed, Ct);

        await harness.Jobs.EnqueueAsync(Request(JobKinds.Scrub), Ct);

        var act = () => harness.Jobs.RequeueAsync(failed.Id, Ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    private sealed record Checkpoint(int Next);
}

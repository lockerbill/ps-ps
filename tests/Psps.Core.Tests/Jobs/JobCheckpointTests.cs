using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Jobs;

/// <summary>What a handler is allowed to write, and what it must not touch (DS §8.9). A checkpoint is a
/// NARROW write of <c>progress_json</c> and <c>checkpoint_json</c>: the row also carries
/// <c>cancel_requested</c>, which another request sets while the handler is working, and a whole-row write
/// from the handler's in-memory snapshot would stamp that flag straight back to false.</summary>
public sealed class JobCheckpointTests
{
    private static readonly JobProgress SomeProgress = new(3, 10, 0, 0, "/vol/a.bin");

    [Fact]
    public async Task A_checkpoint_writes_progress_and_resume_state()
    {
        var ct = TestContext.Current.CancellationToken;
        var (index, context) = await NewRunningJobAsync(ct);

        await context.CheckpointAsync(new Checkpoint("n_02"), SomeProgress, ct);

        var stored = await ((IJobRepository)index).GetByIdAsync(context.Job.Id, ct);
        stored!.CheckpointJson.Should().Contain("n_02");
        stored.ProgressJson.Should().Contain("\"Done\":3");
    }

    /// <summary>The race the pre-checkpoint cancel poll cannot close on its own: the poll says "not
    /// cancelled", the cancel lands, and the checkpoint follows. It must not lose the flag — the handler
    /// would then run to the end of a job the operator has already cancelled.</summary>
    [Fact]
    public async Task A_cancel_landing_between_the_poll_and_the_checkpoint_is_not_lost()
    {
        var ct = TestContext.Current.CancellationToken;
        var (index, context) = await NewRunningJobAsync(ct);
        var jobs = new JobService(index, new FakeClock(), new JobSignal(), new CurrentJob());

        (await context.IsCancelRequestedAsync(ct)).Should().BeFalse();

        // Between the poll and the checkpoint, on another scope entirely.
        await jobs.CancelAsync(context.Job.Id, ct);

        await context.CheckpointAsync(new Checkpoint("n_03"), SomeProgress, ct);

        var stored = await ((IJobRepository)index).GetByIdAsync(context.Job.Id, ct);
        stored!.CancelRequested.Should().BeTrue("a checkpoint writes progress and resume state, nothing else");
        stored.CheckpointJson.Should().Contain("n_03");
        (await context.IsCancelRequestedAsync(ct)).Should().BeTrue();
    }

    /// <summary>The same rule for the progress-only write, which a job with one long item takes instead.</summary>
    [Fact]
    public async Task A_progress_write_does_not_clobber_the_cancel_flag_either()
    {
        var ct = TestContext.Current.CancellationToken;
        var (index, context) = await NewRunningJobAsync(ct);
        var jobs = new JobService(index, new FakeClock(), new JobSignal(), new CurrentJob());

        await context.CheckpointAsync(new Checkpoint("n_04"), SomeProgress, ct);
        await jobs.CancelAsync(context.Job.Id, ct);

        await context.ProgressAsync(new JobProgress(4, 10, 0, 0, "/vol/b.bin"), ct);

        var stored = await ((IJobRepository)index).GetByIdAsync(context.Job.Id, ct);
        stored!.CancelRequested.Should().BeTrue();
        stored.CheckpointJson.Should().Contain("n_04", "progress-only leaves the resume point where it was");
        stored.ProgressJson.Should().Contain("\"Done\":4");
    }

    /// <summary>A handler never owns <c>status</c>, <c>error</c> or the timestamps, so a checkpoint must not
    /// carry an in-memory snapshot of them into the row either.</summary>
    [Fact]
    public async Task A_checkpoint_never_writes_the_status_the_handler_is_holding()
    {
        var ct = TestContext.Current.CancellationToken;
        var (index, context) = await NewRunningJobAsync(ct);

        context.Job.Status = JobStatus.Queued;
        context.Job.Error = "not the handler's to set";

        await context.CheckpointAsync(new Checkpoint("n_05"), SomeProgress, ct);

        var stored = await ((IJobRepository)index).GetByIdAsync(context.Job.Id, ct);
        stored!.Status.Should().Be(JobStatus.Running);
        stored.Error.Should().BeNull();
    }

    private static async Task<(InMemoryIndex Index, JobContext Context)> NewRunningJobAsync(CancellationToken ct)
    {
        var index = new InMemoryIndex();
        var repository = (IJobRepository)index;
        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = JobKinds.FolderMove,
            Status = JobStatus.Running,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = new DateTimeOffset(2026, 9, 18, 0, 0, 0, TimeSpan.Zero),
        };

        await repository.AddAsync(job, ct);
        return (index, new JobContext(job, repository, new FakeClock()));
    }

    private sealed record Checkpoint(string LastNodeId);
}

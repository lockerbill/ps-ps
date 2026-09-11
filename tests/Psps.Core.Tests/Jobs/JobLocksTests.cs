using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>Path locks in the write path (task-2-brief.md step 5; FS §3.3): while a job is queued or running,
/// every write at, under or above one of its locked prefixes is refused with <c>JobConflict</c> — and every
/// READ still works, because a locked subtree is busy, not unavailable.</summary>
public sealed class JobLocksTests
{
    private const string Locked = "/photos";

    private static async Task<ServiceTestHarness> LockedHarnessAsync(CancellationToken ct)
    {
        var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        await TestSupport.UploadAsync(harness, "/photos/a.txt", "a"u8.ToArray());
        await TestSupport.UploadAsync(harness, "/other/a.txt", "b"u8.ToArray());

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [], [VirtualPath.Parse(Locked)]),
            ct);

        return harness;
    }

    [Fact]
    public async Task EnsureFolderAsync_under_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/photos/x"), ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task MoveAsync_out_of_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => harness.Namespace.MoveAsync(VirtualPath.Parse("/photos/a.txt"), VirtualPath.Parse("/other/moved.txt"), false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task MoveAsync_into_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => harness.Namespace.MoveAsync(VirtualPath.Parse("/other/a.txt"), VirtualPath.Parse("/photos/b.txt"), false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task CopyAsync_into_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => harness.Namespace.CopyAsync(VirtualPath.Parse("/other/a.txt"), VirtualPath.Parse("/photos/copy.txt"), false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task CopyAsync_out_of_a_locked_prefix_is_allowed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var copied = await harness.Namespace.CopyAsync(VirtualPath.Parse("/photos/a.txt"), VirtualPath.Parse("/other/copy.txt"), false, ct);

        copied.Node.Path.Should().Be("/other/copy.txt");
    }

    [Fact]
    public async Task DeleteAsync_under_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/photos/a.txt"), false, false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task DeleteAsync_of_an_ancestor_of_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");
        await TestSupport.UploadAsync(harness, "/photos/2024/a.txt", "a"u8.ToArray());

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [], [VirtualPath.Parse("/photos/2024")]),
            ct);

        var act = () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/photos"), true, false, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task PutAsync_under_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var act = () => TestSupport.UploadAsync(harness, "/photos/new.txt", "x"u8.ToArray());

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task BeginAsync_under_a_locked_prefix_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var request = new BeginUploadRequest(
            VirtualPath.Parse("/photos/new.bin"), 10, null, null, null, null, Overwrite: true, "k_test", "rest");

        var act = () => harness.Sessions.BeginAsync(request, ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    [Fact]
    public async Task Reads_of_a_locked_subtree_still_work()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var stat = await harness.Namespace.StatAsync(VirtualPath.Parse("/photos/a.txt"), ct);
        stat.Node.Path.Should().Be("/photos/a.txt");

        var listing = await harness.Namespace.ListAsync(VirtualPath.Parse(Locked), new ListOptions(false, null, 100), ct);
        listing.Items.Should().ContainSingle(n => n.Node.Path == "/photos/a.txt");
    }

    [Fact]
    public async Task Writes_elsewhere_are_unaffected()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);

        var outcome = await TestSupport.UploadAsync(harness, "/other/new.txt", "x"u8.ToArray());

        outcome.Node.Node.Path.Should().Be("/other/new.txt");
    }

    [Fact]
    public async Task A_finished_job_releases_its_locks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);
        var job = harness.Index.Jobs.Values.Single();
        await harness.Jobs.CancelAsync(job.Id, ct);

        var outcome = await TestSupport.UploadAsync(harness, "/photos/new.txt", "x"u8.ToArray());

        outcome.Node.Node.Path.Should().Be("/photos/new.txt");
    }

    /// <summary>The Task 5 seam: while a job's own handler is the one writing (its scope carries
    /// <c>CurrentJob</c>), the lock it holds does not refuse it — otherwise a folder job could never touch the
    /// subtree it locked.</summary>
    [Fact]
    public async Task The_locking_job_can_write_inside_its_own_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);
        harness.CurrentJob.Job = harness.Index.Jobs.Values.Single();

        var outcome = await TestSupport.UploadAsync(harness, "/photos/new.txt", "x"u8.ToArray());

        outcome.Node.Node.Path.Should().Be("/photos/new.txt");
    }

    [Fact]
    public async Task Another_jobs_lock_still_refuses_the_running_job()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = await LockedHarnessAsync(ct);
        var other = await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderCopy, new { }, [], [VirtualPath.Parse("/other")]),
            ct);
        harness.CurrentJob.Job = other;

        var act = () => TestSupport.UploadAsync(harness, "/photos/new.txt", "x"u8.ToArray());

        await act.Should().ThrowAsync<JobConflictException>();
    }
}

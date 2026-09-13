using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>folder-delete</c> job (FS §3.3, §7, DS §8.2): a recursive delete over a subtree that holds
/// files is a lock-guarded, checkpointed job, and the folder rows are its last step.</summary>
public sealed class FolderDeleteJobTests
{
    private const int FileCount = 250;
    private const string Root = "/vol/big";

    [Fact]
    public async Task A_recursive_delete_of_a_subtree_with_files_answers_with_a_job_that_locks_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var first, out var second, out _, out _);
        await SeedAsync(harness, FileCount);

        var outcome = await harness.Namespace.DeleteAsync(VirtualPath.Parse(Root), recursive: true, permanent: false, ct);

        var job = outcome.Job.Should().NotBeNull().And.Subject.As<Job>();
        job.Kind.Should().Be(JobKinds.FolderDelete);
        job.Status.Should().Be(JobStatus.Queued);
        JobService.LockedPrefixesOf(job).Select(p => p.Value).Should().Equal(Root);
        JobService.PartitionIdsOf(job).Should().BeEquivalentTo([first.Id, second.Id]);
        job.ParamsJson.Should().Contain("\"path\":\"/vol/big\"").And.Contain("\"permanent\":false");
    }

    [Fact]
    public async Task An_empty_subtree_is_deleted_synchronously_with_no_job_at_all()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out _, out _);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/empty/deeper"), ct);

        var outcome = await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/empty"), recursive: true, permanent: false, ct);

        outcome.Job.Should().BeNull();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path.StartsWith("/vol/empty", StringComparison.Ordinal));
        harness.Index.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task Running_it_trashes_every_file_checkpoints_as_it_goes_and_removes_the_folder_rows_last()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);

        // Sampled from inside the run, at the 150th file: proves a checkpoint really landed at 100 (and not
        // at every file), and that the folder rows are still there while files are still being trashed.
        FolderJobCheckpoint? midRun = null;
        var midRunFolderStillThere = false;
        var moves = 0;
        Exception? Hook(string operation, ProviderPath path)
        {
            if (operation == "move" && path.Value.StartsWith("vol/big/", StringComparison.Ordinal) && ++moves == 150)
            {
                var row = harness.Index.Jobs.Values.Single();
                midRun = row.CheckpointJson is null ? null : JsonSerializer.Deserialize<FolderJobCheckpoint>(row.CheckpointJson);
                midRunFolderStillThere = harness.Index.Nodes.Values.Any(n => n.Path == Root && n.State == NodeState.Live);
            }

            return null;
        }

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;

        var job = await EnqueueAndRunAsync(harness, permanent: false, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        midRun.Should().NotBeNull();
        midRun!.Done.Should().Be(100);
        midRun.Total.Should().Be(FileCount, "the size of the job is measured once and carried in the checkpoint");
        midRunFolderStillThere.Should().BeTrue("the folder rows go last, after every file underneath");

        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(FileCount);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path.StartsWith(Root, StringComparison.Ordinal) && n.State == NodeState.Live);
        harness.Index.Nodes.Values.Where(n => n.State == NodeState.Trashed).Should().OnlyContain(n => n.TrashReason == TrashReasons.Delete);

        Checkpoint(job).Done.Should().Be(FileCount);
        Progress(job).Done.Should().Be(FileCount);
        Progress(job).Total.Should().Be(FileCount);

        // Nothing is deleted from a provider by a trashing delete (FS §7); the emptied folders are offered to
        // every partition involved, deepest-first, once at the end.
        first.Calls.Should().NotContain(c => c.StartsWith("delete ", StringComparison.Ordinal));
        FolderCleanups(first).Should().Equal("vol/big/sub", "vol/big");
        FolderCleanups(second).Should().Equal("vol/big/sub", "vol/big");
    }

    [Fact]
    public async Task A_provider_failure_partway_fails_the_job_and_leaves_the_rest_live()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);

        Exception? Hook(string operation, ProviderPath path) =>
            operation == "move" && path.Value == "vol/big/f119.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;

        var job = await EnqueueAndRunAsync(harness, permanent: false, ct);

        job.Status.Should().Be(JobStatus.Failed);
        job.Error.Should().Be("the provider said no");
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(119);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Live && n.Kind == NodeKind.File).Should().Be(FileCount - 119);
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == Root && n.Kind == NodeKind.Folder && n.State == NodeState.Live);
        harness.Index.Nodes.Values.Should().Contain(n => n.Path == Root + "/sub" && n.State == NodeState.Live);
    }

    [Fact]
    public async Task Re_queueing_the_failed_job_finishes_it_and_trashes_nothing_twice()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);

        Exception? Hook(string operation, ProviderPath path) =>
            operation == "move" && path.Value == "vol/big/f119.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;
        var failed = await EnqueueAndRunAsync(harness, permanent: false, ct);
        failed.Status.Should().Be(JobStatus.Failed);

        first.ThrowOn = null;
        second.ThrowOn = null;
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(FileCount);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path.StartsWith(Root, StringComparison.Ordinal) && n.State == NodeState.Live);

        // The 19 files trashed between the last checkpoint (100) and the failure (119) are out of the live
        // set and out of the checkpoint, so a resume that simply added to checkpoint.Done would finish
        // claiming 231 of 250. Total is carried, Done is derived from what is LEFT, so the count is right
        // wherever the failure landed.
        Progress(resumed).Total.Should().Be(FileCount);
        Progress(resumed).Done.Should().Be(FileCount);
        Checkpoint(resumed).Done.Should().Be(FileCount);
        Checkpoint(resumed).Total.Should().Be(FileCount);

        // Trashing a file moves its object into a slot named after its own node id, so "nothing trashed
        // twice" is exactly "one slot per file and nothing left in the tree": the second attempt only ever
        // saw the files that were still live.
        var slots = first.Objects.Keys.Concat(second.Objects.Keys)
            .Where(k => k.EndsWith(".bin", StringComparison.Ordinal))
            .ToList();
        slots.Should().HaveCount(FileCount);
        slots.Should().OnlyContain(k => k.StartsWith(".psps-trash/", StringComparison.Ordinal));
        harness.Index.Nodes.Values
            .Where(n => n.State == NodeState.Trashed)
            .Select(n => n.TrashOriginalPath)
            .Should().OnlyHaveUniqueItems();
    }

    /// <summary>The crash that lands BEFORE the first periodic checkpoint. Without a marker checkpoint
    /// written up front, the resumed run finds no checkpoint at all, re-measures the job from a live set the
    /// dead attempt has already shrunk, and finishes reporting 220 of 220 rather than 250 of 250 — the
    /// thirty it really trashed simply vanish from the count.</summary>
    [Fact]
    public async Task A_crash_before_the_first_periodic_checkpoint_still_reports_the_whole_job()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);

        Exception? Hook(string operation, ProviderPath path) =>
            operation == "move" && path.Value == "vol/big/f030.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;

        var failed = await EnqueueAndRunAsync(harness, permanent: false, ct);
        failed.Status.Should().Be(JobStatus.Failed);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(30);
        Checkpoint(failed).LastPath.Should().BeNull("no periodic checkpoint can have landed yet");
        Checkpoint(failed).Total.Should().Be(FileCount, "the marker checkpoint records the size of the job");

        first.ThrowOn = null;
        second.ThrowOn = null;
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded, resumed.Error);
        Progress(resumed).Total.Should().Be(FileCount);
        Progress(resumed).Done.Should().Be(FileCount);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(FileCount);
        harness.Index.Nodes.Values
            .Where(n => n.State == NodeState.Trashed)
            .Select(n => n.TrashOriginalPath)
            .Should().OnlyHaveUniqueItems();
    }

    /// <summary>M-1/M-2. <c>bytesTotal</c> is the size of the whole subtree, measured once at enqueue and
    /// carried in the parameters, so a client's byte progress bar is not pinned at 100 % from the first
    /// checkpoint. <c>bytesDone</c> is DERIVED from what is left, exactly as <c>done</c> is: a resume that
    /// carried the checkpoint's own figure would lose the files trashed between the last checkpoint and the
    /// crash, and would end up disagreeing with <c>done</c>.</summary>
    [Fact]
    public async Task Byte_progress_counts_up_to_the_subtrees_size_across_a_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);
        var subtreeBytes = LiveBytesUnder(harness, Root);
        subtreeBytes.Should().BeGreaterThan(0);

        Exception? Hook(string operation, ProviderPath path) =>
            operation == "move" && path.Value == "vol/big/f119.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;
        var failed = await EnqueueAndRunAsync(harness, permanent: false, ct);
        failed.Status.Should().Be(JobStatus.Failed);

        // Part-way through, and saying so: the whole point of a separate bytesTotal.
        Progress(failed).BytesTotal.Should().Be(subtreeBytes);
        Progress(failed).BytesDone.Should().BeGreaterThan(0).And.BeLessThan(subtreeBytes);

        first.ThrowOn = null;
        second.ThrowOn = null;
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded, resumed.Error);

        // The nineteen files trashed between the checkpoint at 100 and the failure at 119 are out of the live
        // set and out of the checkpoint. Derived from what REMAINS, their bytes are counted; carried from the
        // checkpoint, they would simply be missing.
        Progress(resumed).BytesTotal.Should().Be(subtreeBytes);
        Progress(resumed).BytesDone.Should().Be(subtreeBytes);
        Progress(resumed).Done.Should().Be(FileCount);
    }

    [Fact]
    public async Task A_cancel_stops_it_between_files_leaves_the_rest_live_and_releases_the_lock()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out var first, out var second);
        await SeedAsync(harness, FileCount);

        var moves = 0;
        Exception? Hook(string operation, ProviderPath path)
        {
            if (operation == "move" && path.Value.StartsWith("vol/big/", StringComparison.Ordinal) && ++moves == 50)
            {
                harness.Index.Jobs.Values.Single().CancelRequested = true;
            }

            return null;
        }

        first.ThrowOn = Hook;
        second.ThrowOn = Hook;

        var job = await EnqueueAndRunAsync(harness, permanent: false, ct);

        job.Status.Should().Be(JobStatus.Cancelled);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Trashed).Should().Be(50);
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Live && n.Kind == NodeKind.File).Should().Be(FileCount - 50);

        // A terminal job holds no locks, so the subtree is writable again.
        var write = () => harness.Jobs.EnsureNotLockedAsync(VirtualPath.Parse(Root + "/f000.bin"), ct);
        await write.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Permanent_deletes_the_objects_instead_of_trashing_them()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var firstPartition, out _, out var first, out _);
        await SeedAsync(harness, 20);

        var job = await EnqueueAndRunAsync(harness, permanent: true, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        harness.Index.Nodes.Values.Should().NotContain(n => n.Path.StartsWith(Root, StringComparison.Ordinal));
        harness.Index.Blobs.Should().BeEmpty();
        first.Objects.Should().BeEmpty();
        harness.Index.Partitions[firstPartition.Id].UsedBytes.Should().Be(0);
    }

    /// <summary>I-7. A job gets ONE scope, and therefore one DbContext, for its whole run. `DbSet.Update`
    /// leaves the entity tracked, so without this the tracker would grow by a Node (and a Blob) per file and
    /// every later write would scan the lot — per-file cost growing with how far in the job is, total cost
    /// quadratic. The handler clears it at every checkpoint, which is the one moment it holds nothing it
    /// still needs: the loop re-reads each row it touches.</summary>
    [Fact]
    public async Task The_tracker_is_reset_at_every_checkpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _, out _, out _);
        await SeedAsync(harness, FileCount);

        var job = await EnqueueAndRunAsync(harness, permanent: false, ct);

        job.Status.Should().Be(JobStatus.Succeeded, job.Error);

        // The marker checkpoint a first attempt writes, plus one per hundred files. The final checkpoint
        // needs no reset: the scope is about to go.
        const int expected = 1 + (FileCount / FolderDeleteJob.CheckpointEvery);
        harness.Index.ResetTrackingCalls.Should().Be(expected);
    }

    [Fact]
    public async Task The_handler_answers_to_the_folder_delete_kind()
    {
        using var harness = NewHarness(out _, out _, out _, out _);
        new FolderDeleteJob(harness.Namespace, harness.Index, harness.Index, Microsoft.Extensions.Logging.Abstractions.NullLogger<FolderDeleteJob>.Instance)
            .Kind.Should().Be(JobKinds.FolderDelete);
    }

    private static ServiceTestHarness NewHarness(
        out Partition firstPartition,
        out Partition secondPartition,
        out InMemoryAdapter firstAdapter,
        out InMemoryAdapter secondAdapter)
    {
        firstAdapter = new InMemoryAdapter();
        secondAdapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(
            new FakeAdapterFactory("fake1", firstAdapter),
            new FakeAdapterFactory("fake2", secondAdapter));
        firstPartition = harness.AddPartition("p1", provider: "fake1");
        secondPartition = harness.AddPartition("p2", provider: "fake2");
        return harness;
    }

    /// <summary>Half the files on each partition, and the last fifty in a subfolder so the provider-folder
    /// cleanup has something nested to do.</summary>
    private static async Task SeedAsync(ServiceTestHarness harness, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var name = i.ToString("D3", CultureInfo.InvariantCulture);
            var path = i < count - 50 ? $"{Root}/f{name}.bin" : $"{Root}/sub/f{name}.bin";
            await TestSupport.UploadAsync(
                harness,
                path,
                Encoding.UTF8.GetBytes($"content-{name}"),
                partitionOverride: i % 2 == 0 ? "p1" : "p2");
        }
    }

    private static async Task<Job> EnqueueAndRunAsync(ServiceTestHarness harness, bool permanent, CancellationToken ct)
    {
        var outcome = await harness.Namespace.DeleteAsync(VirtualPath.Parse(Root), recursive: true, permanent, ct);
        return await harness.RunJobToCompletionAsync(outcome.Job!.Id, ct);
    }

    private static List<string> FolderCleanups(InMemoryAdapter adapter) =>
        [.. adapter.Calls
            .Where(c => c.StartsWith("delete-folder-if-empty ", StringComparison.Ordinal))
            .Select(c => c["delete-folder-if-empty ".Length..])];

    /// <summary>The total size of the live files under <paramref name="root"/>, read straight off the fake
    /// index — the oracle the job's <c>bytesTotal</c> is checked against.</summary>
    private static long LiveBytesUnder(ServiceTestHarness harness, string root) =>
        harness.Index.Nodes.Values
            .Where(n => n.Kind == NodeKind.File
                && n.State == NodeState.Live
                && n.Path.StartsWith(root + "/", StringComparison.Ordinal))
            .Sum(n => n.Size);

    private static FolderJobCheckpoint Checkpoint(Job job) =>
        JsonSerializer.Deserialize<FolderJobCheckpoint>(job.CheckpointJson!)!;

    private static JobProgress Progress(Job job) =>
        JsonSerializer.Deserialize<JobProgress>(job.ProgressJson!)!;
}

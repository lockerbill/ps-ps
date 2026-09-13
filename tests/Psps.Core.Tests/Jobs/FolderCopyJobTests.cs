using System.Globalization;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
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

/// <summary>The <c>folder-copy</c> job (FS §3.3, §8.1): one ordinary single-file copy per file, so the copy is
/// dedup-aware and placement-driven exactly as a one-file copy is, with only the destination locked.</summary>
public sealed class FolderCopyJobTests
{
    private const int FileCount = 100;
    private const string From = "/vol/src";
    private const string To = "/vol/dst";

    [Fact]
    public async Task Copying_a_folder_answers_with_a_job_that_locks_the_destination_only()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out _);
        await SeedAsync(harness, FileCount);

        var outcome = await harness.Namespace.CopyAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);

        var job = outcome.Job.Should().NotBeNull().And.Subject.As<Job>();
        outcome.Node.Should().BeNull();
        job.Kind.Should().Be(JobKinds.FolderCopy);
        JobService.LockedPrefixesOf(job).Select(p => p.Value).Should().Equal(To);
        JobService.PartitionIdsOf(job).Should().Equal(partition.Id);

        var intoDestination = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{To}/new"), ct);
        var intoSource = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{From}/new"), ct);
        await intoDestination.Should().ThrowAsync<JobConflictException>();
        await intoSource.Should().NotThrowAsync("a copy reads the source, it does not write it");
    }

    [Fact]
    public async Task With_dedup_on_the_copies_are_references_and_nothing_is_transferred()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out var adapter);
        harness.EnableDedup();
        await SeedAsync(harness, FileCount);
        var usedBefore = harness.Index.Partitions[partition.Id].UsedBytes;
        adapter.Calls.Clear();

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        adapter.Calls.Should().BeEmpty("a reference copy never touches the provider");
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Live && n.Kind == NodeKind.File && n.Path.StartsWith($"{To}/", StringComparison.Ordinal))
            .Should().Be(FileCount);
        harness.Index.Blobs.Should().HaveCount(FileCount, "every copy points at the blob it was copied from");
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(usedBefore);

        // The source is untouched and both paths read back.
        harness.Index.Nodes.Values.Count(n => n.State == NodeState.Live && n.Kind == NodeKind.File && n.Path.StartsWith($"{From}/", StringComparison.Ordinal))
            .Should().Be(FileCount);
    }

    [Fact]
    public async Task With_dedup_off_every_file_is_really_copied_and_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out var adapter);
        harness.DisableDedup();
        await SeedAsync(harness, 10);
        var usedBefore = harness.Index.Partitions[partition.Id].UsedBytes;
        adapter.Calls.Clear();

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        adapter.Calls.Count(c => c.StartsWith("copy vol/src/", StringComparison.Ordinal)).Should().Be(10);
        adapter.Objects.Keys.Count(k => k.StartsWith("vol/dst/", StringComparison.Ordinal)).Should().Be(10);
        harness.Index.Blobs.Should().HaveCount(20);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be(usedBefore * 2);
    }

    [Fact]
    public async Task Empty_source_folders_are_reproduced_at_the_destination()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await SeedAsync(harness, 3);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{From}/nothing/here"), ct);

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain([$"{To}/nothing", $"{To}/nothing/here", $"{To}/sub"]);
    }

    [Fact]
    public async Task Resuming_after_a_failure_copies_only_what_is_left()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        harness.DisableDedup();
        await SeedAsync(harness, FileCount);

        adapter.ThrowOn = (operation, path) =>
            operation == "copy" && path.Value == "vol/src/f040.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        var failed = await EnqueueAndRunAsync(harness, ct);
        failed.Status.Should().Be(JobStatus.Failed);
        harness.Index.Nodes.Values.Count(n => n.Kind == NodeKind.File && n.Path.StartsWith($"{To}/", StringComparison.Ordinal)).Should().Be(40);

        adapter.ThrowOn = null;
        adapter.Calls.Clear();
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded);
        adapter.Calls.Count(c => c.StartsWith("copy vol/src/", StringComparison.Ordinal)).Should().Be(FileCount - 40);
        harness.Index.Nodes.Values.Count(n => n.Kind == NodeKind.File && n.Path.StartsWith($"{To}/", StringComparison.Ordinal)).Should().Be(FileCount);
        adapter.Objects.Keys.Count(k => k.StartsWith("vol/dst/", StringComparison.Ordinal)).Should().Be(FileCount);
    }

    [Fact]
    public async Task A_cancel_stops_it_between_files()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        harness.DisableDedup();
        await SeedAsync(harness, FileCount);

        var copies = 0;
        adapter.ThrowOn = (operation, path) =>
        {
            if (operation == "copy" && path.Value.StartsWith("vol/src/", StringComparison.Ordinal) && ++copies == 20)
            {
                harness.Index.Jobs.Values.Single().CancelRequested = true;
            }

            return null;
        };

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Cancelled);
        harness.Index.Nodes.Values.Count(n => n.Kind == NodeKind.File && n.Path.StartsWith($"{To}/", StringComparison.Ordinal)).Should().Be(20);
    }

    [Fact]
    public async Task A_live_folder_at_the_destination_is_a_conflict()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await SeedAsync(harness, 2);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse(To), ct);

        var act = () => harness.Namespace.CopyAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: true, ct);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task Copying_a_folder_into_its_own_subtree_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await SeedAsync(harness, 2);

        var act = () => harness.Namespace.CopyAsync(VirtualPath.Parse(From), VirtualPath.Parse($"{From}/inside"), overwrite: false, ct);

        await act.Should().ThrowAsync<ConflictException>();
    }

    [Fact]
    public void The_handler_answers_to_the_folder_copy_kind()
    {
        using var harness = NewHarness(out _, out _);
        new FolderCopyJob(harness.Namespace, harness.Index, harness.Index, harness.Index, NullLogger<FolderCopyJob>.Instance)
            .Kind.Should().Be(JobKinds.FolderCopy);
    }

    /// <summary>M-1, for the copy: <c>bytesTotal</c> is the SOURCE subtree's size, measured at enqueue, and
    /// <c>bytesDone</c> walks up to it — including across a resume, where the checkpoint carries it.</summary>
    [Fact]
    public async Task Byte_progress_reports_the_source_subtrees_size_and_reaches_it_across_a_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        harness.DisableDedup();
        await SeedAsync(harness, FileCount);
        var subtreeBytes = LiveBytesUnder(harness, From);
        subtreeBytes.Should().BeGreaterThan(0);

        adapter.ThrowOn = (operation, path) =>
            operation == "copy" && path.Value == "vol/src/f040.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        var failed = await EnqueueAndRunAsync(harness, ct);
        failed.Status.Should().Be(JobStatus.Failed);
        Progress(failed).BytesTotal.Should().Be(subtreeBytes);
        Progress(failed).BytesDone.Should().BeLessThan(subtreeBytes);

        adapter.ThrowOn = null;
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded, resumed.Error);
        Progress(resumed).BytesTotal.Should().Be(subtreeBytes);
        Progress(resumed).BytesDone.Should().Be(subtreeBytes);
        Progress(resumed).Done.Should().Be(FileCount);
    }

    private static ServiceTestHarness NewHarness(out Partition partition, out InMemoryAdapter adapter)
    {
        var harness = new ServiceTestHarness();
        partition = harness.AddPartition("p1");
        adapter = harness.AdapterFor(partition);
        return harness;
    }

    private static async Task SeedAsync(ServiceTestHarness harness, int count)
    {
        for (var i = 0; i < count; i++)
        {
            var name = i.ToString("D3", CultureInfo.InvariantCulture);
            var path = i < count - 1 ? $"{From}/f{name}.bin" : $"{From}/sub/f{name}.bin";
            await TestSupport.UploadAsync(harness, path, Encoding.UTF8.GetBytes($"content-{name}"));
        }
    }

    private static async Task<Job> EnqueueAndRunAsync(ServiceTestHarness harness, CancellationToken ct)
    {
        var outcome = await harness.Namespace.CopyAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);
        return await harness.RunJobToCompletionAsync(outcome.Job!.Id, ct);
    }

    private static long LiveBytesUnder(ServiceTestHarness harness, string root) =>
        harness.Index.Nodes.Values
            .Where(n => n.Kind == NodeKind.File
                && n.State == NodeState.Live
                && n.Path.StartsWith(root + "/", StringComparison.Ordinal))
            .Sum(n => n.Size);

    private static JobProgress Progress(Job job) =>
        JsonSerializer.Deserialize<JobProgress>(job.ProgressJson!)!;
}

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

/// <summary>The <c>folder-move</c> job (DS §8.2): the index moves at once, inside the same transaction that
/// creates the job, and the objects catch up under two locked prefixes.</summary>
public sealed class FolderMoveJobTests
{
    private const int FileCount = 100;
    private const string From = "/vol/src";
    private const string To = "/vol/dst";

    [Fact]
    public async Task The_index_is_rewritten_at_enqueue_while_the_objects_are_still_where_they_were()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition, out var adapter);
        await SeedAsync(harness, FileCount);

        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);

        var job = outcome.Job.Should().NotBeNull().And.Subject.As<Job>();
        outcome.Node.Should().BeNull();
        job.Kind.Should().Be(JobKinds.FolderMove);
        JobService.LockedPrefixesOf(job).Select(p => p.Value).Should().Equal(From, To);
        JobService.PartitionIdsOf(job).Should().Equal(partition.Id);

        // Every node is already at its new path...
        var stat = await harness.Namespace.StatAsync(VirtualPath.Parse($"{To}/f000.bin"), ct);
        stat.Node.Path.Should().Be($"{To}/f000.bin");
        var gone = () => harness.Namespace.StatAsync(VirtualPath.Parse($"{From}/f000.bin"), ct);
        await gone.Should().ThrowAsync<NotFoundException>();

        // ...while its object is still at the old one, and a download follows the ref rather than the path.
        adapter.Objects.Should().ContainKey("vol/src/f000.bin");
        var download = await harness.Download.OpenAsync(VirtualPath.Parse($"{To}/f000.bin"), null, ct);
        await using (download)
        {
            using var buffer = new MemoryStream();
            await download.Content.CopyToAsync(buffer, ct);
            buffer.ToArray().Should().Equal(Encoding.UTF8.GetBytes("content-000"));
        }
    }

    [Fact]
    public async Task Both_prefixes_refuse_writes_while_the_job_is_queued()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await SeedAsync(harness, 2);

        await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);

        var intoSource = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{From}/new"), ct);
        var intoDestination = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{To}/new"), ct);
        var elsewhere = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse("/vol/unrelated"), ct);

        await intoSource.Should().ThrowAsync<JobConflictException>();
        await intoDestination.Should().ThrowAsync<JobConflictException>();
        await elsewhere.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Running_it_moves_every_object_in_path_order_and_cleans_the_emptied_source_folders()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        await SeedAsync(harness, FileCount);

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        adapter.Objects.Keys.Should().NotContain(k => k.StartsWith("vol/src/", StringComparison.Ordinal));
        adapter.Objects.Should().ContainKey("vol/dst/f000.bin").And.ContainKey("vol/dst/sub/f099.bin");

        var moves = MoveCalls(adapter);
        moves.Should().HaveCount(FileCount);
        moves.Should().BeInAscendingOrder(StringComparer.Ordinal);
        moves[0].Should().Be("vol/src/f000.bin -> vol/dst/f000.bin");

        // Every blob now points at the object's new home.
        harness.Index.Blobs.Values.Should().OnlyContain(b => b.ProviderRef.StartsWith("vol/dst/", StringComparison.Ordinal));

        FolderCleanups(adapter).Should().Equal("vol/src/sub", "vol/src");

        var write = () => harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{From}/new"), ct);
        await write.Should().NotThrowAsync("a finished job holds no locks");
    }

    [Fact]
    public async Task A_reference_node_moves_in_the_index_only()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        harness.EnableDedup();

        var content = "shared bytes"u8.ToArray();
        await TestSupport.UploadAsync(harness, $"{From}/a.bin", content);
        await TestSupport.UploadAsync(harness, $"{From}/b.bin", content);
        harness.Index.Blobs.Should().HaveCount(1, "dedup made the second upload a reference");

        var job = await EnqueueAndRunAsync(harness, ct);

        job.Status.Should().Be(JobStatus.Succeeded);
        MoveCalls(adapter).Should().Equal("vol/src/a.bin -> vol/dst/a.bin");
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain([$"{To}/a.bin", $"{To}/b.bin"]);
    }

    [Fact]
    public async Task Resuming_after_a_failure_moves_only_what_is_left_and_never_moves_an_object_onto_itself()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        await SeedAsync(harness, FileCount);

        adapter.ThrowOn = (operation, path) =>
            operation == "move" && path.Value == "vol/src/f040.bin"
                ? new StorageException("fake", "the provider said no")
                : null;

        var failed = await EnqueueAndRunAsync(harness, ct);
        failed.Status.Should().Be(JobStatus.Failed);
        adapter.Objects.Keys.Count(k => k.StartsWith("vol/dst/", StringComparison.Ordinal)).Should().Be(40);

        adapter.ThrowOn = null;
        adapter.Calls.Clear();
        harness.Index.Jobs[failed.Id].Status = JobStatus.Queued;

        var resumed = await harness.RunJobToCompletionAsync(failed.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded);
        adapter.Objects.Keys.Should().NotContain(k => k.StartsWith("vol/src/", StringComparison.Ordinal));
        adapter.Objects.Keys.Count(k => k.StartsWith("vol/dst/", StringComparison.Ordinal)).Should().Be(FileCount);

        // The 40 already moved are recognised by a stat of their new path and skipped; nothing is ever asked
        // to move onto itself.
        var resumedMoves = MoveCalls(adapter);
        resumedMoves.Should().HaveCount(FileCount - 40);
        resumedMoves.Should().OnlyContain(m => m.StartsWith("vol/src/", StringComparison.Ordinal));
        adapter.Calls.Should().Contain("stat vol/dst/f000.bin");
    }

    /// <summary>The crash window inside one file: <c>adapter.MoveAsync</c> returned, and the
    /// <c>blobs.provider_ref</c> update that should have followed it never committed. The object is at its
    /// new path under a ref the row has never seen, and nothing is left where the row still points — so
    /// re-issuing the move would call <c>MoveAsync(old ref → new path)</c> against a source that is gone, and
    /// would do so on every attempt from here to eternity. The resumed run must ADOPT what is there
    /// instead.</summary>
    [Fact]
    public async Task A_file_whose_object_moved_but_whose_blob_row_did_not_is_adopted_rather_than_moved_again()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        await SeedAsync(harness, FileCount);

        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);
        var job = harness.Index.Jobs[outcome.Job!.Id];

        // The provider half of the first file, without the index half — exactly what a crash between the two
        // leaves behind. The checkpoint is the one a dead first attempt would have written, so the resumed
        // run probes rather than assuming it is starting fresh.
        await adapter.MoveAsync(new ProviderRef("vol/src/f000.bin"), ProviderPath.Parse("vol/dst/f000.bin"), ct);
        job.CheckpointJson = JsonSerializer.Serialize(new FolderJobCheckpoint(null, 0, 0, FileCount));
        adapter.Calls.Clear();

        var resumed = await harness.RunJobToCompletionAsync(job.Id, ct);

        resumed.Status.Should().Be(JobStatus.Succeeded, resumed.Error);
        BlobRefOf(harness, $"{To}/f000.bin").Should().Be("vol/dst/f000.bin");
        MoveCalls(adapter).Should().NotContain(m => m.StartsWith("vol/src/f000.bin", StringComparison.Ordinal));
        adapter.Objects.Keys.Count(k => k.StartsWith("vol/dst/", StringComparison.Ordinal)).Should().Be(FileCount);
        adapter.Objects.Keys.Should().NotContain(k => k.StartsWith("vol/src/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_live_file_at_the_destination_needs_overwrite_and_is_trashed_before_the_rewrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        await SeedAsync(harness, 2);
        var occupant = await TestSupport.UploadAsync(harness, To, "in the way"u8.ToArray());

        var refused = () => harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);
        await refused.Should().ThrowAsync<AlreadyExistsException>();
        harness.Index.Jobs.Should().BeEmpty("a refused move enqueues nothing");

        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: true, ct);

        outcome.Job.Should().NotBeNull();
        harness.Index.Nodes[occupant.Node.Node.Id].State.Should().Be(NodeState.Trashed);
        harness.Index.Nodes[occupant.Node.Node.Id].TrashReason.Should().Be(TrashReasons.Overwrite);
        adapter.Objects[$".psps-trash/{occupant.Node.Node.Id}/dst"].Should().Equal("in the way"u8.ToArray());
    }

    [Fact]
    public async Task A_live_folder_at_the_destination_is_a_conflict_even_with_overwrite()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await SeedAsync(harness, 2);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse(To), ct);

        var act = () => harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: true, ct);

        await act.Should().ThrowAsync<ConflictException>();
        harness.Index.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task A_folder_with_no_files_under_it_moves_synchronously()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out _);
        await harness.Namespace.EnsureFolderAsync(VirtualPath.Parse($"{From}/deeper"), ct);

        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);

        outcome.Job.Should().BeNull();
        outcome.Node!.Node.Path.Should().Be(To);
        harness.Index.Nodes.Values.Select(n => n.Path).Should().Contain([To, $"{To}/deeper"]);
        harness.Index.Jobs.Should().BeEmpty();
    }

    [Fact]
    public void The_handler_answers_to_the_folder_move_kind()
    {
        using var harness = NewHarness(out _, out _);
        new FolderMoveJob(
            harness.Namespace, harness.Index, harness.Index, harness.Index, harness.Registry, harness.Index,
            NullLogger<FolderMoveJob>.Instance).Kind.Should().Be(JobKinds.FolderMove);
    }

    /// <summary>M-1. A move reports the subtree's size in bytes as well as in files, and the two counters are
    /// independent: part-way through, <c>bytesDone</c> is short of <c>bytesTotal</c> rather than equal to it.
    /// The figure comes from the parameters, measured over the OLD paths at enqueue, so the rewrite that
    /// happens in the same transaction cannot disturb it.</summary>
    [Fact]
    public async Task Byte_progress_reports_the_subtrees_size_and_reaches_it_across_a_resume()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _, out var adapter);
        await SeedAsync(harness, FileCount);
        var subtreeBytes = LiveBytesUnder(harness, From);
        subtreeBytes.Should().BeGreaterThan(0);

        adapter.ThrowOn = (operation, path) =>
            operation == "move" && path.Value == "vol/src/f040.bin"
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
        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(From), VirtualPath.Parse(To), overwrite: false, ct);
        return await harness.RunJobToCompletionAsync(outcome.Job!.Id, ct);
    }

    /// <summary>The subtree's own moves, oldest first — the setup uploads' temp-to-final moves are excluded by
    /// the <c>vol/src/</c> source filter.</summary>
    private static List<string> MoveCalls(InMemoryAdapter adapter) =>
        [.. adapter.Calls
            .Where(c => c.StartsWith("move vol/src/", StringComparison.Ordinal) && c.Contains("-> vol/dst/", StringComparison.Ordinal))
            .Select(c => c["move ".Length..])];

    private static string BlobRefOf(ServiceTestHarness harness, string nodePath)
    {
        var node = harness.Index.Nodes.Values.Single(n => n.Path == nodePath);
        return harness.Index.Blobs[node.BlobId!].ProviderRef;
    }

    private static List<string> FolderCleanups(InMemoryAdapter adapter) =>
        [.. adapter.Calls
            .Where(c => c.StartsWith("delete-folder-if-empty ", StringComparison.Ordinal))
            .Select(c => c["delete-folder-if-empty ".Length..])];

    private static long LiveBytesUnder(ServiceTestHarness harness, string root) =>
        harness.Index.Nodes.Values
            .Where(n => n.Kind == NodeKind.File
                && n.State == NodeState.Live
                && n.Path.StartsWith(root + "/", StringComparison.Ordinal))
            .Sum(n => n.Size);

    private static JobProgress Progress(Job job) =>
        JsonSerializer.Deserialize<JobProgress>(job.ProgressJson!)!;
}

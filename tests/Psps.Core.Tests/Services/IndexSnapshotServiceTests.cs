using System.IO.Compression;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The index snapshot itself (FS §11, DS §8.8): export, gzip, one object per target partition, one
/// row each, and the retention sweep — the one and only place in M8 that deletes a provider object (FS §7).
///
/// <para>The rules that matter here are which partitions a snapshot goes to, that a partition which refuses
/// it does not cost the others their copy, and that nothing of the local working file survives the run:
/// a data directory quietly filling up with copies of the database is a disk-full outage a week later.</para></summary>
public sealed class IndexSnapshotServiceTests
{
    private const string AProvider = "fake";
    private const string BProvider = "fake-b";
    private const string CProvider = "fake-c";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness() =>
        new(new FakeAdapterFactory(AProvider), new FakeAdapterFactory(BProvider), new FakeAdapterFactory(CProvider));

    /// <summary>Two partitions tagged <c>index-backup</c> and one untagged active one.</summary>
    private static (Partition First, Partition Second, Partition Untagged) Seed(ServiceTestHarness harness) => (
        harness.AddPartition("backup-1", provider: AProvider, tags: [IndexSnapshotService.BackupTag]),
        harness.AddPartition("backup-2", provider: BProvider, tags: [IndexSnapshotService.BackupTag]),
        harness.AddPartition("plain", provider: CProvider));

    /// <summary>One snapshot run, driven straight through the service. The job row is finished afterwards
    /// because <c>index-snapshot</c> is a singleton kind: a second run would otherwise be refused by the job
    /// table rather than reaching the code under test.</summary>
    private static async Task<IndexSnapshotResult> RunAsync(ServiceTestHarness harness)
    {
        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), Ct);
        try
        {
            return await harness.IndexSnapshots.CreateAsync(new JobContext(job, harness.Index, harness.Clock), Ct);
        }
        finally
        {
            job.Status = JobStatus.Succeeded;
            await ((IJobRepository)harness.Index).UpdateAsync(job, Ct);
        }
    }

    private static byte[] Gunzip(byte[] compressed)
    {
        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream();
        gzip.CopyTo(output);
        return output.ToArray();
    }

    private static byte[] ObjectAt(ServiceTestHarness harness, Partition partition, string name) =>
        harness.AdapterFor(partition).Objects[IndexPaths.Snapshot(name).Value];

    [Fact]
    public async Task CreateAsync_gzips_the_export_onto_every_tagged_partition_and_records_a_row_each()
    {
        var harness = NewHarness();
        var (first, second, untagged) = Seed(harness);

        var result = await RunAsync(harness);

        result.Name.Should().Be(IndexPaths.SnapshotName(harness.Clock.UtcNow));
        result.PartitionIds.Should().BeEquivalentTo([first.Id, second.Id]);

        foreach (var partition in new[] { first, second })
        {
            var stored = ObjectAt(harness, partition, result.Name);
            Gunzip(stored).Should().Equal(harness.Exporter.Content, "the object is the gzipped export, byte for byte");
            stored.Length.Should().Be((int)result.Size, "the recorded size is the COMPRESSED size — what the provider holds");
        }

        harness.AdapterFor(untagged).Objects.Keys.Should().NotContain(k => k.StartsWith(IndexPaths.Prefix, StringComparison.Ordinal));

        var rows = await ((IIndexSnapshotRepository)harness.Index).ListAsync(null, Ct);
        rows.Should().HaveCount(2);
        rows.Select(r => r.PartitionId).Should().BeEquivalentTo([first.Id, second.Id]);
        rows.Should().AllSatisfy(row =>
        {
            row.Name.Should().Be(result.Name);
            row.Size.Should().Be(result.Size);
            row.ProviderRef.Should().NotBeNullOrEmpty();
            row.CreatedAt.Should().Be(harness.Clock.UtcNow);
        });
    }

    [Fact]
    public async Task Without_a_tagged_partition_every_active_one_is_a_target()
    {
        var harness = NewHarness();
        var active = harness.AddPartition("active", provider: AProvider);
        var readOnly = harness.AddPartition("read-only", provider: BProvider, state: PartitionState.ReadOnly);
        var draining = harness.AddPartition("draining", provider: CProvider, state: PartitionState.Draining);

        var result = await RunAsync(harness);

        result.PartitionIds.Should().Equal([active.Id]);
        harness.AdapterFor(readOnly).Objects.Should().BeEmpty();
        harness.AdapterFor(draining).Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task Retention_deletes_the_oldest_beyond_snapshotsToKeep_from_the_provider_and_the_table()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);
        harness.Settings.Current.Index.SnapshotsToKeep = 2;

        var oldest = await RunAsync(harness);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var middle = await RunAsync(harness);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var newest = await RunAsync(harness);

        newest.Deleted.Should().Be(2, "one copy of the oldest snapshot went from each of the two target partitions");

        foreach (var partition in new[] { first, second })
        {
            var objects = harness.AdapterFor(partition).Objects.Keys;
            objects.Should().NotContain(IndexPaths.Snapshot(oldest.Name).Value);
            objects.Should().Contain(IndexPaths.Snapshot(middle.Name).Value);
            objects.Should().Contain(IndexPaths.Snapshot(newest.Name).Value);
        }

        var rows = await ((IIndexSnapshotRepository)harness.Index).ListAsync(null, Ct);
        rows.Should().HaveCount(4);
        rows.Select(r => r.Name).Distinct().Should().BeEquivalentTo([middle.Name, newest.Name]);
    }

    [Fact]
    public async Task A_partition_that_refuses_the_object_is_logged_and_the_others_still_get_their_copy()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);
        harness.AdapterFor(first).ThrowOn = (operation, _) =>
            operation == "put" ? new StorageException("fake", "the provider said no") : null;

        var result = await RunAsync(harness);

        result.PartitionIds.Should().Equal([second.Id]);
        harness.AdapterFor(second).Objects.Keys.Should().Contain(IndexPaths.Snapshot(result.Name).Value);

        var rows = await ((IIndexSnapshotRepository)harness.Index).ListAsync(null, Ct);
        rows.Should().ContainSingle().Which.PartitionId.Should().Be(second.Id);

        var warning = harness.IndexSnapshotLog.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        warning.Message.Should().Contain("backup-1");
    }

    [Fact]
    public async Task The_snapshot_fails_when_no_partition_accepted_it()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);
        foreach (var partition in new[] { first, second })
        {
            harness.AdapterFor(partition).ThrowOn = (operation, _) =>
                operation == "put" ? new StorageException("fake", "the provider said no") : null;
        }

        var act = async () => await RunAsync(harness);

        await act.Should().ThrowAsync<InvalidOperationException>();
        (await ((IIndexSnapshotRepository)harness.Index).ListAsync(null, Ct)).Should().BeEmpty();
    }

    [Fact]
    public async Task The_snapshot_fails_when_there_is_nowhere_to_put_it()
    {
        var harness = NewHarness();
        harness.AddPartition("off", provider: AProvider, state: PartitionState.Disabled);

        var act = async () => await RunAsync(harness);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task The_local_working_copy_is_removed_when_the_run_succeeds()
    {
        var harness = NewHarness();
        Seed(harness);

        await RunAsync(harness);

        SnapshotWorkingFiles(harness).Should().BeEmpty("the gzip and the export it came from are the size of the whole index");
    }

    [Fact]
    public async Task The_local_working_copy_is_removed_when_the_run_fails()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);
        foreach (var partition in new[] { first, second })
        {
            harness.AdapterFor(partition).ThrowOn = (operation, _) =>
                operation == "put" ? new StorageException("fake", "the provider said no") : null;
        }

        var act = async () => await RunAsync(harness);
        await act.Should().ThrowAsync<InvalidOperationException>();

        SnapshotWorkingFiles(harness).Should().BeEmpty();
    }

    [Fact]
    public async Task A_resumed_run_uploads_only_the_partitions_the_checkpoint_does_not_name()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);

        // What a crash after the first partition leaves behind: the name it used, the id it finished, and
        // the local gzip still on disk.
        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), Ct);
        var name = IndexPaths.SnapshotName(harness.Clock.UtcNow);
        var archive = Path.Combine(harness.DataDir, "snapshots", name);
        Directory.CreateDirectory(Path.GetDirectoryName(archive)!);
        await using (var file = File.Create(archive))
        await using (var gzip = new GZipStream(file, CompressionLevel.SmallestSize))
        {
            await gzip.WriteAsync(harness.Exporter.Content, Ct);
        }

        var context = new JobContext(job, harness.Index, harness.Clock);
        await context.CheckpointAsync(new IndexSnapshotCheckpoint(name, [first.Id]), new JobProgress(1, 2, 0, 0, null), Ct);

        var result = await harness.IndexSnapshots.CreateAsync(context, Ct);

        result.Name.Should().Be(name, "the copy that is already on a partition must not be given a second name");
        result.PartitionIds.Should().BeEquivalentTo([first.Id, second.Id]);
        harness.Exporter.Exports.Should().BeEmpty("the local file was still there, so the index is not exported twice");
        harness.AdapterFor(first).Objects.Should().BeEmpty("the partition the checkpoint names is not written again");
        Gunzip(ObjectAt(harness, second, name)).Should().Equal(harness.Exporter.Content);
    }

    [Fact]
    public async Task A_resumed_run_whose_local_copy_is_gone_starts_over_under_a_new_name()
    {
        var harness = NewHarness();
        var (first, second, _) = Seed(harness);

        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.IndexSnapshot, new object(), [], []), Ct);
        var context = new JobContext(job, harness.Index, harness.Clock);
        var lost = IndexPaths.SnapshotName(harness.Clock.UtcNow.AddDays(-1));
        await context.CheckpointAsync(new IndexSnapshotCheckpoint(lost, [first.Id]), new JobProgress(1, 2, 0, 0, null), Ct);

        var result = await harness.IndexSnapshots.CreateAsync(context, Ct);

        // One name, one set of bytes: re-exporting under the OLD name would leave two different databases
        // sharing it across partitions, and a restore picks by name alone.
        result.Name.Should().Be(IndexPaths.SnapshotName(harness.Clock.UtcNow));
        result.PartitionIds.Should().BeEquivalentTo([first.Id, second.Id]);
        harness.AdapterFor(first).Objects.Keys.Should().Contain(IndexPaths.Snapshot(result.Name).Value);
        harness.AdapterFor(second).Objects.Keys.Should().Contain(IndexPaths.Snapshot(result.Name).Value);
    }

    [Fact]
    public async Task ListAsync_returns_every_recorded_snapshot_newest_first()
    {
        var harness = NewHarness();
        Seed(harness);

        var older = await RunAsync(harness);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        var newer = await RunAsync(harness);

        var listed = await harness.IndexSnapshots.ListAsync(Ct);

        listed.Should().HaveCount(4);
        listed.Take(2).Select(s => s.Name).Should().AllBe(newer.Name);
        listed.Skip(2).Select(s => s.Name).Should().AllBe(older.Name);
    }

    [Fact]
    public void Targets_prefers_the_tagged_partitions_whatever_state_they_are_in()
    {
        var tagged = NewPartition("tagged", PartitionState.ReadOnly, [IndexSnapshotService.BackupTag]);
        var active = NewPartition("active", PartitionState.Active, []);

        IndexSnapshotService.Targets([tagged, active]).Should().Equal([tagged]);
    }

    [Fact]
    public void Targets_never_includes_a_partition_that_cannot_be_reached()
    {
        var disabled = NewPartition("disabled", PartitionState.Disabled, [IndexSnapshotService.BackupTag]);
        var unreachable = NewPartition("unreachable", PartitionState.Unreachable, [IndexSnapshotService.BackupTag]);
        var active = NewPartition("active", PartitionState.Active, []);

        IndexSnapshotService.Targets([disabled, unreachable, active]).Should().Equal([active]);
    }

    [Fact]
    public void Targets_falls_back_to_the_active_partitions_only()
    {
        var active = NewPartition("active", PartitionState.Active, []);
        var readOnly = NewPartition("read-only", PartitionState.ReadOnly, []);
        var draining = NewPartition("draining", PartitionState.Draining, []);

        IndexSnapshotService.Targets([active, readOnly, draining]).Should().Equal([active]);
    }

    private static Partition NewPartition(string name, PartitionState state, IReadOnlyList<string> tags) => new()
    {
        Id = Id.New(Id.Partition),
        Name = name,
        Provider = "fake",
        State = state,
        Tags = [.. tags],
    };

    private static IReadOnlyList<string> SnapshotWorkingFiles(ServiceTestHarness harness)
    {
        var directory = Path.Combine(harness.DataDir, "snapshots");
        return Directory.Exists(directory) ? Directory.GetFileSystemEntries(directory) : [];
    }
}

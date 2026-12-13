using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>A single-file move or rename racing a drain/rebalance migration of the same blob (M12.6d). Drain
/// and rebalance lock no paths, so nothing kept the two apart:
///
/// <list type="bullet">
/// <item>the move read the blob, moved the object on the provider and then wrote back the WHOLE row it had read,
/// so a migration committing in between was undone — the target kept an orphan at the old mirrored path (which
/// a rescan adopts) and both partitions' <c>used_bytes</c> were off; on an id-addressed provider the
/// migration's source delete then removed the very object the index was left pointing at;</item>
/// <item>the migration's compare-and-swap looked at the blob row only, and on an id-addressed provider (Drive,
/// OneDrive, Dropbox) a rename leaves <c>provider_ref</c> as it was, so a rename during the transfer passed it
/// and the target copy landed at the OLD path (ADR-0002, ADR-0009: files mirror the virtual tree).</item>
/// </list>
///
/// <para>Every fact runs against a path-addressed and an id-addressed fake. The move always wins: a migration
/// it overtakes is superseded and cleans up its copy, and one that committed first is followed.</para></summary>
public sealed class MigrationMoveRaceTests
{
    private const string SourceProvider = "fake";
    private const string TargetProvider = "fake-target";
    private static readonly byte[] Content = "bytes that are moving twice"u8.ToArray();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rename_racing_a_migration_commit_leaves_no_orphan_and_keeps_the_new_path(bool idAddressed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (harness, source, target) = NewHarness(idAddressed);
        using var _ = harness;

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob!.Id, ct))!;

        // The migration has copied, verified and moved the object onto the target's mirrored path, and stops
        // there, before its commit.
        var migration = ParkAfterMove(harness.AdapterFor(target), "vol/x.bin", out var migrationParked, out var migrationRelease,
            () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct));
        (await Task.WhenAny(migrationParked, migration)).Should().BeSameAs(migrationParked, "the migration reaches its move");

        // The rename has read the node and the blob and stops at its first write, before anything moves.
        var gate = new TransactionGate(harness.Index);
        var rename = await gate.ParkAsync(
            "rename",
            () => harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/x.bin"), VirtualPath.Parse("/vol/y.bin"), overwrite: false, ct));

        // Let the migration commit in the rename's gap: without the blob lock it runs to the end here.
        migrationRelease.SetResult();
        await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(1), ct));

        gate.Release();
        var renameError = await Record.ExceptionAsync(() => rename);
        var error = await Record.ExceptionAsync(() => migration);

        renameError.Should().BeNull("the user's move wins the race");
        await AssertOneCoherentCopyAtAsync(harness, source, target, holder.Node.Id, blob.Id, "vol/y.bin", ct);
        error.Should().BeOfType<MigrationSupersededException>("the rename held the blob and moved its holder before the migration could commit");
        harness.Index.Blobs[blob.Id].PartitionId.Should().Be(source.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_migration_commit_landing_after_a_renames_provider_move_is_superseded(bool idAddressed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (harness, source, target) = NewHarness(idAddressed);
        using var _ = harness;

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob!.Id, ct))!;

        // The migration has copied, verified and moved the object onto the target's mirrored path, and stops
        // there, before its commit.
        var migration = ParkAfterMove(harness.AdapterFor(target), "vol/x.bin", out var migrationParked, out var migrationRelease,
            () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct));
        (await Task.WhenAny(migrationParked, migration)).Should().BeSameAs(migrationParked, "the migration reaches its move");

        // The rename has written the node's new path and moved the object on the source, and stops before
        // writing the blob row.
        var rename = ParkAfterMove(harness.AdapterFor(source), "vol/y.bin", out var renameParked, out var renameRelease,
            () => harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/x.bin"), VirtualPath.Parse("/vol/y.bin"), overwrite: false, ct));
        (await Task.WhenAny(renameParked, rename)).Should().BeSameAs(renameParked, "the rename reaches its provider move");

        migrationRelease.SetResult();
        await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(1), ct));

        renameRelease.SetResult();
        var renameError = await Record.ExceptionAsync(() => rename);
        var error = await Record.ExceptionAsync(() => migration);

        renameError.Should().BeNull("the user's move wins the race");
        await AssertOneCoherentCopyAtAsync(harness, source, target, holder.Node.Id, blob.Id, "vol/y.bin", ct);
        error.Should().BeOfType<MigrationSupersededException>("the holder is no longer at the path the copy was written to");
        harness.Index.Blobs[blob.Id].PartitionId.Should().Be(source.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_migration_whose_holder_was_renamed_during_transfer_is_superseded(bool idAddressed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (harness, source, target) = NewHarness(idAddressed);
        using var _ = harness;

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob!.Id, ct))!;

        var migration = ParkAfterMove(harness.AdapterFor(target), "vol/x.bin", out var migrationParked, out var migrationRelease,
            () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct));
        (await Task.WhenAny(migrationParked, migration)).Should().BeSameAs(migrationParked, "the migration reaches its move");

        // The whole rename happens while the migration's copy sits, finished, at the OLD path on the target.
        await harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/x.bin"), VirtualPath.Parse("/vol/y.bin"), overwrite: false, ct);

        migrationRelease.SetResult();
        var error = await Record.ExceptionAsync(() => migration);

        await AssertOneCoherentCopyAtAsync(harness, source, target, holder.Node.Id, blob.Id, "vol/y.bin", ct);
        error.Should().BeOfType<MigrationSupersededException>("the holder is no longer at the path the copy was written to");
        harness.Index.Blobs[blob.Id].PartitionId.Should().Be(source.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_rename_waiting_on_a_migration_commit_moves_the_migrated_object(bool idAddressed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (harness, source, target) = NewHarness(idAddressed);
        using var _ = harness;

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob!.Id, ct))!;

        // The migration is parked at the start of its commit transaction (holding the blob lock).
        var who = new AsyncLocal<string?>();
        var armed = false;
        var commitParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var commitRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.AdapterFor(target).AfterMove = (to, _) =>
        {
            armed |= to.Value == "vol/x.bin";
            return Task.CompletedTask;
        };
        harness.Index.BeforeTransaction = async _ =>
        {
            if (armed && who.Value == "migration")
            {
                armed = false;
                commitParked.SetResult();
                await commitRelease.Task;
            }
        };

        var migration = Task.Run(
            async () =>
            {
                who.Value = "migration";
                await harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct);
            },
            ct);
        (await Task.WhenAny(commitParked.Task, migration)).Should().BeSameAs(commitParked.Task, "the migration reaches its commit");

        var rename = harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/x.bin"), VirtualPath.Parse("/vol/y.bin"), overwrite: false, ct);
        await Task.WhenAny(rename, Task.Delay(TimeSpan.FromMilliseconds(300), ct));

        commitRelease.SetResult();
        var migrationError = await Record.ExceptionAsync(() => migration);
        await rename;

        await AssertOneCoherentCopyAtAsync(harness, source, target, holder.Node.Id, blob.Id, "vol/y.bin", ct);

        // Whichever went first, nothing is lost; with the lock the migration commits and the rename follows it.
        if (migrationError is null)
        {
            harness.Index.Blobs[blob.Id].PartitionId.Should().Be(target.Id);
        }
        else
        {
            migrationError.Should().BeOfType<MigrationSupersededException>();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reference_rename_racing_a_migration_commit_leaves_the_object_with_its_holder(bool idAddressed)
    {
        var ct = TestContext.Current.CancellationToken;
        var (harness, source, target) = NewHarness(idAddressed);
        using var _ = harness;
        harness.EnableDedup();

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        var reference = (await TestSupport.UploadAsync(harness, "/vol/r.bin", Content)).Node;
        reference.Node.IsCanonical.Should().BeFalse("the second upload of the same bytes is a dedup reference");
        reference.Blob!.Id.Should().Be(holder.Blob!.Id);

        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob.Id, ct))!;

        var migration = ParkAfterMove(harness.AdapterFor(target), "vol/x.bin", out var migrationParked, out var migrationRelease,
            () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct));
        (await Task.WhenAny(migrationParked, migration)).Should().BeSameAs(migrationParked, "the migration reaches its move");

        // A reference rename is index work only: park it at its (only) transaction.
        var gate = new TransactionGate(harness.Index);
        var rename = await gate.ParkAsync(
            "rename",
            () => harness.Namespace.MoveAsync(VirtualPath.Parse("/vol/r.bin"), VirtualPath.Parse("/vol/s.bin"), overwrite: false, ct));

        migrationRelease.SetResult();
        await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(1), ct));
        gate.Release();
        await rename;
        await migration;

        var row = harness.Index.Blobs[blob.Id];
        row.PartitionId.Should().Be(target.Id, "renaming a reference does not touch the holder's object, so the migration stands");
        row.HolderNodeId.Should().Be(holder.Node.Id);
        harness.AdapterFor(target).PathOf(new ProviderRef(row.ProviderRef)).Value.Should().Be("vol/x.bin");

        var renamed = harness.Index.Nodes[reference.Node.Id];
        renamed.Path.Should().Be("/vol/s.bin");
        renamed.State.Should().Be(NodeState.Live);
        renamed.IsCanonical.Should().BeFalse();
        renamed.BlobId.Should().Be(blob.Id);

        Objects(harness.AdapterFor(source)).Should().BeEmpty();
        Objects(harness.AdapterFor(target)).Should().Equal("vol/x.bin");
        harness.Index.Partitions[source.Id].UsedBytes.Should().Be(0);
        harness.Index.Partitions[target.Id].UsedBytes.Should().Be(Content.Length);
        harness.Index.Reservations.Should().BeEmpty();

        await AssertRescanImportsNothingAsync(harness, source, ct);
        await AssertRescanImportsNothingAsync(harness, target, ct);
    }

    private static (ServiceTestHarness Harness, Partition Source, Partition Target) NewHarness(bool idAddressed)
    {
        var harness = new ServiceTestHarness(new FakeAdapterFactory(SourceProvider), new FakeAdapterFactory(TargetProvider));
        var source = harness.AddPartition("a", provider: SourceProvider);
        var target = harness.AddPartition("b", provider: TargetProvider);
        harness.AdapterFor(source).IdAddressed = idAddressed;
        harness.AdapterFor(target).IdAddressed = idAddressed;
        return (harness, source, target);
    }

    /// <summary>Starts <paramref name="operation"/> and parks it right after its provider move onto
    /// <paramref name="path"/> (the move is done; whatever comes next is not).</summary>
    private static Task ParkAfterMove(
        InMemoryAdapter adapter,
        string path,
        out Task parked,
        out TaskCompletionSource release,
        Func<Task> operation)
    {
        var parkedSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSource = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.AfterMove = async (to, _) =>
        {
            if (to.Value == path && !parkedSource.Task.IsCompleted)
            {
                parkedSource.SetResult();
                await releaseSource.Task;
            }
        };

        parked = parkedSource.Task;
        release = releaseSource;
        return Task.Run(operation);
    }

    /// <summary>The end state every interleaving must reach: the holder is live at the new path, the blob row
    /// names exactly one partition whose object sits at that path with the right bytes, nothing is anywhere
    /// else (the old mirrored path least of all), the counters agree and a rescan finds nothing to import.</summary>
    private static async Task AssertOneCoherentCopyAtAsync(
        ServiceTestHarness harness,
        Partition source,
        Partition target,
        string holderId,
        string blobId,
        string newPath,
        CancellationToken ct)
    {
        var node = harness.Index.Nodes[holderId];
        node.State.Should().Be(NodeState.Live);
        node.Path.Should().Be("/" + newPath);
        node.BlobId.Should().Be(blobId);

        var row = harness.Index.Blobs[blobId];
        row.HolderNodeId.Should().Be(holderId);
        var home = row.PartitionId == source.Id ? source : target;
        var away = home == source ? target : source;

        var homeAdapter = harness.AdapterFor(home);
        homeAdapter.PathOf(new ProviderRef(row.ProviderRef)).Value.Should().Be(newPath, "the stored object sits at the holder's current mirrored path");
        Objects(homeAdapter).Should().Equal(newPath);
        homeAdapter.Objects[newPath].Should().Equal(Content);
        Objects(harness.AdapterFor(away)).Should().BeEmpty("no copy is left behind at the old path or anywhere else");

        harness.Index.Partitions[home.Id].UsedBytes.Should().Be(Content.Length);
        harness.Index.Partitions[away.Id].UsedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();

        var download = await harness.Download.OpenAsync(VirtualPath.Parse("/" + newPath), null, ct);
        await using (download.Content)
        {
            using var buffer = new MemoryStream();
            await download.Content.CopyToAsync(buffer, ct);
            buffer.ToArray().Should().Equal(Content);
        }

        await AssertRescanImportsNothingAsync(harness, source, ct);
        await AssertRescanImportsNothingAsync(harness, target, ct);
    }

    private static async Task AssertRescanImportsNothingAsync(ServiceTestHarness harness, Partition partition, CancellationToken ct)
    {
        harness.Index.BeforeTransaction = null;
        var parameters = new RescanParams(partition.Id, AdoptMissingAsDeleted: false);
        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Rescan, parameters, [partition.Id], []), ct);
        var report = await harness.Rescan.RunAsync(new JobContext(job, harness.Index, harness.Clock), parameters, ct);

        report.Imported.Should().Be(0, "nothing on partition '{0}' is an object the index does not know", partition.Name);
        report.Missing.Should().Be(0, "everything the index places on partition '{0}' is there", partition.Name);
        report.Conflicts.Should().Be(0);
    }

    private static List<string> Objects(InMemoryAdapter adapter) =>
        [.. adapter.Objects.Keys.Where(k => !k.EndsWith(".psps-meta.json", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    /// <summary>Parks ONE named operation at the start of its first index transaction until
    /// <see cref="Release"/>, as <see cref="TrashConcurrentDedupTests"/> does.</summary>
    private sealed class TransactionGate
    {
        private readonly AsyncLocal<string?> _who = new();
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _target;

        public TransactionGate(InMemoryIndex index)
        {
            index.BeforeTransaction = async _ =>
            {
                if (_target is not null && string.Equals(_who.Value, _target, StringComparison.Ordinal))
                {
                    _target = null;
                    _parked.SetResult();
                    await _release.Task;
                }
            };
        }

        public async Task<Task> ParkAsync(string name, Func<Task> operation)
        {
            _target = name;
            var running = RunAsync(name, operation);

            if (await Task.WhenAny(_parked.Task, running) != _parked.Task)
            {
                await running;
                throw new InvalidOperationException($"'{name}' finished without reaching a transaction to park at.");
            }

            return running;
        }

        public void Release() => _release.SetResult();

        private async Task RunAsync(string name, Func<Task> operation)
        {
            _who.Value = name;
            await operation();
        }
    }
}

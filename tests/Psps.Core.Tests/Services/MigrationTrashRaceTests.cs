using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>A migration's commit landing in the middle of a trash of the same blob (M12 final review, F1).
/// The trash decides under the blob's lock, moves the object into its trash slot on the SOURCE partition and
/// then commits the blob row it read. The migration's compare-and-swap used to run outside that lock, so it
/// could re-read the row in the trash's gap (still the source and the live path), commit the target copy, and
/// then be overwritten by the trash's commit: the index said "source, trash slot" (true), the target kept an
/// orphan copy at the live mirrored path that a rescan would later adopt as the file the user had just
/// deleted, and the source's <c>used_bytes</c> was one size short.
///
/// <para>Deterministic: the migration is parked right after its move onto the target's final name (the copy
/// is complete; only the commit is left), the trash then runs up to the start of ITS commit and parks there,
/// and only then is the migration let go. With the commit under the blob lock the migration waits for the trash, sees
/// the row it started from is gone, and ends superseded.</para></summary>
public sealed class MigrationTrashRaceTests
{
    private const string SourceProvider = "fake";
    private const string TargetProvider = "fake-target";
    private static readonly byte[] Content = "bytes on their way out"u8.ToArray();

    [Fact]
    public async Task A_migration_committing_while_its_blob_is_trashed_is_superseded_and_leaves_the_trash_intact()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(SourceProvider), new FakeAdapterFactory(TargetProvider));
        var source = harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        var sourceAdapter = harness.AdapterFor(source);
        var targetAdapter = harness.AdapterFor(target);

        var holder = (await TestSupport.UploadAsync(harness, "/vol/x.bin", Content, partitionOverride: source.Name)).Node;
        harness.Index.SnapshotReads = true;
        var blob = (await ((IBlobRepository)harness.Index).GetByIdAsync(holder.Blob!.Id, ct))!;

        // The migration has copied, verified and moved the object onto the target's live path, and stops
        // right there, before it commits (and before it takes any lock to do so).
        var migrationParked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var migrationRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        targetAdapter.AfterMove = async (to, _) =>
        {
            if (to.Value == "vol/x.bin")
            {
                migrationParked.SetResult();
                await migrationRelease.Task;
            }
        };

        var migration = harness.Migrator.MigrateAsync(blob, target, "j_test", null, ct);
        (await Task.WhenAny(migrationParked.Task, migration)).Should().BeSameAs(migrationParked.Task, "the migration reaches its move");

        // The trash takes the blob lock, reads the row (source, live path), moves the object into its slot
        // on the source and stops right before committing that.
        var gate = new TransactionGate(harness.Index);
        var trash = await gate.ParkAsync(
            "trash", () => harness.Trash.TrashFileAsync(Copy(holder.Node), TrashReasons.Delete, ct));

        // Let the migration commit. Without the lock it runs to the end here; with it, it waits.
        migrationRelease.SetResult();
        await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(1), ct));

        gate.Release();
        await trash;

        var error = await Record.ExceptionAsync(() => migration);
        error.Should().BeOfType<MigrationSupersededException>("the trash re-homed the object before the migration could commit");

        var slot = $".psps-trash/{holder.Node.Id}/x.bin";
        var row = (await ((IBlobRepository)harness.Index).GetByIdAsync(blob.Id, ct))!;
        row.PartitionId.Should().Be(source.Id);
        row.ProviderRef.Should().Be(slot);

        var node = harness.Index.Nodes[holder.Node.Id];
        node.State.Should().Be(NodeState.Trashed);
        node.TrashProviderRef.Should().Be(slot);

        sourceAdapter.Objects.Keys.Where(k => !k.EndsWith(".psps-meta.json", StringComparison.Ordinal))
            .Should().ContainSingle().Which.Should().Be(slot);
        sourceAdapter.Objects[slot].Should().Equal(Content);
        targetAdapter.Objects.Keys.Should().BeEmpty("the superseded migration cleans up the copy it made, so no rescan can adopt it");

        harness.Index.Partitions[source.Id].UsedBytes.Should().Be(Content.Length);
        harness.Index.Partitions[target.Id].UsedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();

        var restored = await harness.Trash.RestoreAsync(new RestoreRequest(holder.Node.Id), ct);
        restored.Node.State.Should().Be(NodeState.Live);
        sourceAdapter.Objects["vol/x.bin"].Should().Equal(Content);
    }

    private static Node Copy(Node node) => new()
    {
        Id = node.Id,
        ParentId = node.ParentId,
        Name = node.Name,
        Kind = node.Kind,
        Path = node.Path,
        State = node.State,
        Size = node.Size,
        ContentType = node.ContentType,
        Mtime = node.Mtime,
        CreatedAt = node.CreatedAt,
        UpdatedAt = node.UpdatedAt,
        BlobId = node.BlobId,
        IsCanonical = node.IsCanonical,
        UserMetaJson = node.UserMetaJson,
        TrashedAt = node.TrashedAt,
        TrashOriginalPath = node.TrashOriginalPath,
        TrashReason = node.TrashReason,
        TrashProviderRef = node.TrashProviderRef,
    };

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

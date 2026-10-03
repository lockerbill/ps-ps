using System.Security.Cryptography;
using System.Text.Json;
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

/// <summary>DS §8.6 <c>MigrateBlob</c>: the ONE cross-partition mover. It streams a blob from its partition to
/// another, verifies the SHA-256 on the wire, commits the index only if the row is still the one it started
/// from (the compare-and-swap), and only then deletes the source — the single FS §7 delete a migration is
/// allowed to perform. Node rows never move: it is the BLOB that migrates, so every reference follows.</summary>
public sealed class BlobMigratorTests
{
    private const string SourceProvider = "fake";
    private const string TargetProvider = "fake-target";
    private const long MiB = 1024 * 1024;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness()
    {
        var harness = new ServiceTestHarness(new FakeAdapterFactory(SourceProvider), new FakeAdapterFactory(TargetProvider));
        harness.EnableDedup();
        return harness;
    }

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static Partition AddSource(ServiceTestHarness harness, string name = "A") =>
        harness.AddPartition(name, provider: SourceProvider);

    private static Partition AddTarget(ServiceTestHarness harness, string name = "B", long? capacityBytes = null) =>
        harness.AddPartition(name, provider: TargetProvider, capacityBytes: capacityBytes);

    private static async Task<(Blob Blob, Node Holder)> SeedAsync(
        ServiceTestHarness harness,
        string path,
        byte[] content,
        Partition on)
    {
        var outcome = await TestSupport.UploadAsync(harness, path, content, partitionOverride: on.Name);
        return (outcome.Node.Blob!, outcome.Node.Node);
    }

    private static Task<Node?> NodeAtAsync(ServiceTestHarness harness, string path) =>
        ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse(path), Ct);

    private static Task<Blob?> BlobAsync(ServiceTestHarness harness, string blobId) =>
        ((IBlobRepository)harness.Index).GetByIdAsync(blobId, Ct);

    private static Task<Partition?> PartitionAsync(ServiceTestHarness harness, string id) =>
        ((IPartitionRepository)harness.Index).GetByIdAsync(id, Ct);

    [Fact]
    public async Task A_live_holder_moves_to_the_target_and_every_reference_follows()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload((int)(3 * MiB), 1);

        var (blob, holder) = await SeedAsync(harness, "/vol/a.bin", content, source);
        // A second node on the same content: with dedup on it is a REFERENCE, and it must keep resolving.
        await TestSupport.UploadAsync(harness, "/vol/copy.bin", content, partitionOverride: source.Name);

        var sourceAdapter = harness.AdapterFor(source);
        var targetAdapter = harness.AdapterFor(target);

        var outcome = await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        outcome.BlobId.Should().Be(blob.Id);
        outcome.Bytes.Should().Be(3 * MiB);
        outcome.FromPartitionId.Should().Be(source.Id);
        outcome.ToPartitionId.Should().Be(target.Id);

        targetAdapter.Objects.Should().ContainKey("vol/a.bin");
        targetAdapter.Objects["vol/a.bin"].Should().Equal(content);
        sourceAdapter.Objects.Should().NotContainKey("vol/a.bin");

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.PartitionId.Should().Be(target.Id);
        stored.ProviderRef.Should().Be("vol/a.bin");

        (await PartitionAsync(harness, source.Id))!.UsedBytes.Should().Be(0);
        (await PartitionAsync(harness, target.Id))!.UsedBytes.Should().Be(3 * MiB);
        harness.Index.Reservations.Should().BeEmpty();

        // Node rows are untouched: a migration moves the BLOB, not the namespace.
        var holderNow = (await NodeAtAsync(harness, "/vol/a.bin"))!;
        holderNow.Id.Should().Be(holder.Id);
        holderNow.IsCanonical.Should().BeTrue();
        holderNow.BlobId.Should().Be(blob.Id);

        var reference = (await NodeAtAsync(harness, "/vol/copy.bin"))!;
        reference.BlobId.Should().Be(blob.Id);

        foreach (var path in new[] { "/vol/a.bin", "/vol/copy.bin" })
        {
            var info = await harness.Namespace.StatAsync(VirtualPath.Parse(path), Ct);
            info.Partition!.Name.Should().Be("B", "both references resolve to wherever the blob now is");
        }
    }

    [Fact]
    public async Task The_provider_hash_recorded_is_the_one_the_target_reported()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var targetAdapter = harness.AdapterFor(target);
        targetAdapter.ProviderHash = "aabbcc";
        targetAdapter.ProviderHashKindOnPut = "md5";

        var (blob, _) = await SeedAsync(harness, "/vol/hash.bin", Payload(1024, 2), source);
        await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.ProviderHash.Should().Be("aabbcc");
        stored.ProviderHashKind.Should().Be("md5");
    }

    [Fact]
    public async Task A_blob_larger_than_the_part_size_is_forwarded_in_ordered_parts()
    {
        using var harness = NewHarness();
        harness.Settings.Current.Upload.PartSize = MiB;
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload((int)(2 * MiB) + 7, 3);

        var (blob, _) = await SeedAsync(harness, "/vol/big.bin", content, source);
        var targetAdapter = harness.AdapterFor(target);
        targetAdapter.Calls.Clear();

        await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        var transfer = targetAdapter.Calls.Where(c => c.StartsWith("begin-upload", StringComparison.Ordinal)
            || c.StartsWith("write-part", StringComparison.Ordinal)
            || c.StartsWith("complete-upload", StringComparison.Ordinal)).ToList();

        transfer.Should().HaveCount(5);
        transfer[0].Should().StartWith("begin-upload ");
        transfer[1].Should().EndWith("#1");
        transfer[2].Should().EndWith("#2");
        transfer[3].Should().EndWith("#3");
        transfer[4].Should().StartWith("complete-upload ");

        var landed = targetAdapter.Objects["vol/big.bin"];
        landed.Should().Equal(content);
        Convert.ToHexStringLower(SHA256.HashData(landed)).Should().Be(blob.Sha256);
    }

    [Fact]
    public async Task A_trashed_holder_moves_its_slot_and_its_sidecar()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload(4096, 4);

        var (blob, holder) = await SeedAsync(harness, "/vol/gone.bin", content, source);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.bin"), false, false, Ct);

        var sourceAdapter = harness.AdapterFor(source);
        var targetAdapter = harness.AdapterFor(target);
        var slotObject = $".psps-trash/{holder.Id}/gone.bin";
        var slotSidecar = $".psps-trash/{holder.Id}/.psps-meta.json";
        sourceAdapter.Objects.Should().ContainKey(slotObject);

        await harness.Migrator.MigrateAsync((await BlobAsync(harness, blob.Id))!, target, "j_test", null, Ct);

        targetAdapter.Objects.Should().ContainKey(slotObject);
        targetAdapter.Objects[slotObject].Should().Equal(content);
        targetAdapter.Objects.Should().ContainKey(slotSidecar);
        sourceAdapter.Objects.Should().NotContainKey(slotObject);
        sourceAdapter.Objects.Should().NotContainKey(slotSidecar);

        var sidecar = JsonSerializer.Deserialize<JsonElement>(targetAdapter.Objects[slotSidecar]);
        sidecar.GetProperty("originalPath").GetString().Should().Be("/vol/gone.bin");
        sidecar.GetProperty("reason").GetString().Should().Be("delete");
        sidecar.GetProperty("sha256").GetString().Should().Be(blob.Sha256);
        sidecar.GetProperty("size").GetInt64().Should().Be(content.Length);
        sidecar.GetProperty("trashedAt").GetDateTimeOffset().Should().Be(harness.Clock.UtcNow);

        var trashed = (await ((INodeRepository)harness.Index).GetByIdAsync(holder.Id, Ct))!;
        trashed.TrashProviderRef.Should().Be(slotObject);
        (await BlobAsync(harness, blob.Id))!.ProviderRef.Should().Be(slotObject);
    }

    [Fact]
    public async Task The_target_temporary_is_a_psps_upload_name_beside_the_destination_and_is_gone_afterwards()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/sub/temp.bin", Payload(2048, 5), source);
        var targetAdapter = harness.AdapterFor(target);

        await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        var put = targetAdapter.Calls.Single(c => c.StartsWith("put ", StringComparison.Ordinal))["put ".Length..];
        put.Should().MatchRegex(@"^vol/sub/\.psps-upload-[0-9A-Z]{26}-temp\.bin$");
        targetAdapter.Objects.Keys.Should().NotContain(k => k.Contains(".psps-upload-", StringComparison.Ordinal));
        targetAdapter.Objects.Should().ContainKey("vol/sub/temp.bin");
    }

    [Fact]
    public async Task A_sha256_mismatch_deletes_the_target_copy_marks_the_blob_and_never_touches_the_source()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/rot.bin", Payload(4096, 6), source);
        var sourceAdapter = harness.AdapterFor(source);
        var targetAdapter = harness.AdapterFor(target);

        // The provider's bytes drifted from what the index records — exactly what a full scrub looks for.
        sourceAdapter.OverwriteObjectBytes(new ProviderPath("vol/rot.bin"), Payload(4096, 7));

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<IntegrityException>().Where(e => e.Message.Contains(blob.Id, StringComparison.Ordinal));

        targetAdapter.Objects.Should().BeEmpty("the target copy is a temporary, and the only thing a mismatch deletes");
        sourceAdapter.Objects.Should().ContainKey("vol/rot.bin");

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.PartitionId.Should().Be(source.Id);
        stored.VerifyStatus.Should().Be(VerifyStatus.HashMismatch);
        stored.VerifyDetail.Should().Contain("migration");
        harness.Index.Reservations.Should().BeEmpty();
        (await PartitionAsync(harness, target.Id))!.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task A_target_that_cannot_take_the_bytes_is_refused_before_anything_is_written()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness, capacityBytes: 1024);

        var (blob, _) = await SeedAsync(harness, "/vol/toobig.bin", Payload(8192, 8), source);
        var targetAdapter = harness.AdapterFor(target);
        targetAdapter.Calls.Clear();

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<InsufficientStorageException>();
        targetAdapter.Calls.Should().BeEmpty();
        targetAdapter.Objects.Should().BeEmpty();
        harness.AdapterFor(source).Objects.Should().ContainKey("vol/toobig.bin");
    }

    [Fact]
    public async Task A_job_holding_the_holders_live_path_refuses_the_migration_before_any_provider_call()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/locked.bin", Payload(512, 9), source);
        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [source.Id], [VirtualPath.Parse("/vol")]), Ct);

        var targetAdapter = harness.AdapterFor(target);
        targetAdapter.Calls.Clear();

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<JobConflictException>();
        targetAdapter.Calls.Should().BeEmpty();
        harness.Index.Reservations.Should().BeEmpty("the lock is checked before anything is reserved");
    }

    [Fact]
    public async Task A_blob_row_that_changed_under_the_migration_is_superseded_and_the_target_copy_goes()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload(4096, 10);

        var (blob, _) = await SeedAsync(harness, "/vol/race.bin", content, source);
        var reference = (await TestSupport.UploadAsync(harness, "/vol/race2.bin", content, partitionOverride: source.Name)).Node.Node;

        var targetAdapter = harness.AdapterFor(target);

        // Another actor re-homes the blob between the copy and the commit: the move onto the destination is
        // the last provider call before the transaction, so that is where the race is injected.
        targetAdapter.ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal))
            {
                harness.Index.Blobs[blob.Id].HolderNodeId = reference.Id;
            }

            return null;
        };

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<MigrationSupersededException>().Where(e => e.Message.Contains(blob.Id, StringComparison.Ordinal));

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.PartitionId.Should().Be(source.Id, "a superseded commit writes nothing");
        stored.ProviderRef.Should().Be("vol/race.bin");
        targetAdapter.Objects.Should().BeEmpty("the copy the target holds has no index row and is cleaned up");
        harness.Index.Reservations.Should().BeEmpty();
        (await PartitionAsync(harness, target.Id))!.UsedBytes.Should().Be(0);
    }

    [Fact]
    public async Task Migrating_a_blob_to_the_partition_it_is_already_on_is_a_validation_error()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/same.bin", Payload(64, 11), source);

        var act = () => harness.Migrator.MigrateAsync(blob, source, "j_test", null, Ct);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Theory]
    [InlineData(PartitionState.ReadOnly)]
    [InlineData(PartitionState.Draining)]
    public async Task A_target_that_is_not_a_legal_destination_is_a_validation_error(PartitionState state)
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        target.State = state;

        var (blob, _) = await SeedAsync(harness, "/vol/state.bin", Payload(64, 12), source);

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("active");
    }

    /// <summary>A target that is switched off or unreachable is not the same answer as one that is simply not
    /// a legal destination: a drain or a rebalance skips it and retries later, and REST says 503.</summary>
    [Theory]
    [InlineData(PartitionState.Disabled)]
    [InlineData(PartitionState.Unreachable)]
    public async Task A_target_that_cannot_be_used_is_a_partition_unavailable_error(PartitionState state)
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        target.State = state;

        var (blob, _) = await SeedAsync(harness, "/vol/target-down.bin", Payload(64, 17), source);

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        (await act.Should().ThrowAsync<PartitionUnavailableException>()).Which.PartitionName.Should().Be("B");
    }

    [Theory]
    [InlineData(PartitionState.Disabled)]
    [InlineData(PartitionState.Unreachable)]
    public async Task A_source_that_cannot_be_read_is_a_partition_unavailable_error(PartitionState state)
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/down.bin", Payload(64, 13), source);
        source.State = state;

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<PartitionUnavailableException>();
    }

    [Fact]
    public async Task The_read_goes_through_the_bandwidth_governor()
    {
        using var harness = NewHarness();
        harness.Settings.Current.Jobs.MaxBytesPerSecond = MiB;
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/slow.bin", Payload((int)(3 * MiB), 14), source);
        harness.GovernorDelays.Clear();

        await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        // The harness records the waits instead of sleeping them, so the fake clock never advances and the
        // bucket never refills: each wait is the whole debt so far, and the LAST one is the debt for the
        // whole transfer — 3 MiB at 1 MiB/s, less the second of budget the bucket started with.
        harness.GovernorDelays.Should().NotBeEmpty();
        harness.GovernorDelays[^1].TotalSeconds.Should().BeApproximately(2, 0.01);
    }

    [Fact]
    public async Task Bytes_are_reported_to_the_progress_sink_as_they_stream()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/progress.bin", Payload(9000, 15), source);

        var reported = new List<long>();
        await harness.Migrator.MigrateAsync(blob, target, "j_test", new CollectingProgress(reported), Ct);

        reported.Should().NotBeEmpty();
        reported.Sum().Should().Be(9000);
    }

    [Fact]
    public async Task A_source_delete_that_fails_still_leaves_the_migration_successful_and_warns_with_ids_only()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/stuck.bin", Payload(1024, 16), source);
        var sourceAdapter = harness.AdapterFor(source);
        sourceAdapter.ThrowOn = (op, _) =>
            string.Equals(op, "delete", StringComparison.Ordinal) ? new StorageException("fake", "refused") : null;

        var outcome = await harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        outcome.ToPartitionId.Should().Be(target.Id);
        (await BlobAsync(harness, blob.Id))!.PartitionId.Should().Be(target.Id);
        harness.AdapterFor(target).Objects.Should().ContainKey("vol/stuck.bin");

        var warning = harness.MigratorLog.Entries.Should().ContainSingle(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning).Subject;
        warning.Message.Should().Contain(blob.Id).And.Contain(source.Id);
        warning.Message.Should().NotContain("/vol/stuck.bin");
    }

    /// <summary>The holder row gets the same compare-and-swap as the blob (DS §8.6): a restore, a purge or a
    /// re-home that lands while the bytes are in flight must not be stamped over by the minutes-old copy the
    /// migration loaded before it started.</summary>
    [Fact]
    public async Task A_trashed_holder_row_that_changed_under_the_migration_is_superseded()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload(4096, 18);

        var (blob, holder) = await SeedAsync(harness, "/vol/holder-race.bin", content, source);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/holder-race.bin"), false, false, Ct);

        var sourceAdapter = harness.AdapterFor(source);
        var targetAdapter = harness.AdapterFor(target);
        var slotObject = $".psps-trash/{holder.Id}/holder-race.bin";

        // Another actor re-homes the slot between the copy and the commit.
        targetAdapter.ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal))
            {
                harness.Index.Nodes[holder.Id].TrashProviderRef = "somebody-elses-ref";
            }

            return null;
        };

        var stale = (await BlobAsync(harness, blob.Id))!;
        var act = () => harness.Migrator.MigrateAsync(stale, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<MigrationSupersededException>();

        targetAdapter.Objects.Should().BeEmpty("the copy and its sidecar have no index row and are cleaned up");
        sourceAdapter.Objects.Should().ContainKey(slotObject);

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.PartitionId.Should().Be(source.Id);
        stored.ProviderRef.Should().Be(slotObject);

        var trashed = (await ((INodeRepository)harness.Index).GetByIdAsync(holder.Id, Ct))!;
        trashed.TrashProviderRef.Should().Be("somebody-elses-ref", "the other actor's write is left exactly as it was");
    }

    /// <summary>A target that stops reading a part early (DS §5 forbids it) leaves the rest of the source
    /// unread, so the SHA-256 would come out wrong through no fault of the source. That must fail the copy,
    /// never mark a healthy blob corrupt.</summary>
    [Fact]
    public async Task A_target_that_under_consumes_a_part_fails_the_copy_without_blaming_the_blob()
    {
        using var harness = NewHarness();
        harness.Settings.Current.Upload.PartSize = 1024;
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/shortread.bin", Payload(4096, 19), source);
        var targetAdapter = harness.AdapterFor(target);
        targetAdapter.UnderConsumePartBytes = 512;

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<InvalidOperationException>();

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.VerifyStatus.Should().Be(VerifyStatus.Ok, "the fault was the target's, not the content's");
        stored.PartitionId.Should().Be(source.Id);
        harness.AdapterFor(source).Objects.Should().ContainKey("vol/shortread.bin");
        targetAdapter.Objects.Should().BeEmpty("the multipart session is aborted and the temporary discarded");
        harness.Index.Reservations.Should().BeEmpty();
    }

    /// <summary>The hash-mismatch mark is a verdict like any other (DS §8.7): it is written by
    /// compare-and-update on the identity the migration read the bytes from. A blob whose row moved while
    /// this copy was running belongs to whoever moved it, and a finding about the bytes THIS run read must
    /// not be stamped onto it.</summary>
    [Fact]
    public async Task A_hash_mismatch_is_not_marked_on_a_blob_whose_row_moved_under_the_migration()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);

        var (blob, _) = await SeedAsync(harness, "/vol/rot-race.bin", Payload(4096, 20), source);
        harness.AdapterFor(source).OverwriteObjectBytes(new ProviderPath("vol/rot-race.bin"), Payload(4096, 21));

        var repointed = false;
        harness.Index.BeforeBlobWrite = id =>
        {
            if (!repointed && string.Equals(id, blob.Id, StringComparison.Ordinal))
            {
                repointed = true;
                harness.Index.RepointBlob(id, providerRef: "vol/rot-race.bin#migrated");
            }
        };

        var act = () => harness.Migrator.MigrateAsync(blob, target, "j_test", null, Ct);

        await act.Should().ThrowAsync<IntegrityException>();

        repointed.Should().BeTrue("the migration did reach the mark");

        var stored = (await BlobAsync(harness, blob.Id))!;
        stored.ProviderRef.Should().Be("vol/rot-race.bin#migrated", "the row belongs to the writer that moved it");
        stored.VerifyStatus.Should().Be(VerifyStatus.Ok, "a moved blob is never stamped");
        stored.LastVerifiedAt.Should().BeNull();
    }

    private sealed class CollectingProgress(List<long> sink) : IProgress<long>
    {
        public void Report(long value) => sink.Add(value);
    }

    /// <summary>M12 (ADR-0031): only a LIVE holder's mirrored path is case guarded on the target. A trashed
    /// holder lands in its own <c>.psps-trash/&lt;nodeId&gt;/</c> slot, a name unique to that node, so a live
    /// case sibling of its original path on the target is no obstacle.</summary>
    [Fact]
    public async Task A_trashed_holder_is_not_case_guarded()
    {
        using var harness = NewHarness();
        var source = AddSource(harness);
        var target = AddTarget(harness);
        var content = Payload(1024, 30);

        var (blob, holder) = await SeedAsync(harness, "/vol/gone.bin", content, source);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.bin"), false, false, Ct);
        await SeedAsync(harness, "/vol/Gone.bin", Payload(512, 31), target);

        var outcome = await harness.Migrator.MigrateAsync((await BlobAsync(harness, blob.Id))!, target, "j_test", null, Ct);

        outcome.ToPartitionId.Should().Be(target.Id);
        harness.AdapterFor(target).Objects.Should().ContainKey($".psps-trash/{holder.Id}/gone.bin");
    }
}

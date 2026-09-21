using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

// A local name for the domain record: the sibling Psps.Core.Upload namespace (ChunkAligner,
// KeyedAsyncLock) is a member of the enclosing Psps.Core namespace, so an unqualified "Upload"
// here would resolve to THAT namespace, not this type — enclosing-scope namespace members are
// checked before using directives. The alias changes nothing about the type itself (still
// Psps.Core.Domain.Upload everywhere else); it just gives this file a name that does not collide.
using UploadRow = Psps.Core.Domain.Upload;

namespace Psps.Core.Tests.Services;

/// <summary>The rescan itself (FS §4.4, §11, DS §8.8): what one walk of a provider tree does to the index.
///
/// <para>Two rules hold every one of these tests together. The first is that a rescan NEVER deletes — not a
/// provider object, not an index row — which is why the adapter's call log is asserted as often as the
/// report is. The second is that it is honest about what it could not do: an object it cannot account for is
/// counted as <c>skipped</c> and logged, and the walk carries on, because a rescan is what an operator
/// reaches for when things are already wrong.</para></summary>
public sealed class RescanServiceTests
{
    private const string OtherProvider = "fake-b";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ── import ──────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Objects_the_index_does_not_know_are_imported_with_their_folders()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var a = Bytes("a.txt contents");
        var b = Bytes("b.bin contents, longer");
        await PutAsync(adapter, "vol/a.txt", a);
        await PutAsync(adapter, "vol/sub/b.bin", b);

        var report = await RunAsync(harness, partition);

        report.Imported.Should().Be(2);
        report.Matched.Should().Be(0);
        report.Skipped.Should().Be(0);

        var folder = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol"), Ct);
        folder!.Kind.Should().Be(NodeKind.Folder);
        (await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/sub"), Ct))!.Kind.Should().Be(NodeKind.Folder);

        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        node!.Kind.Should().Be(NodeKind.File);
        node.State.Should().Be(NodeState.Live);
        node.IsCanonical.Should().BeTrue();
        node.Size.Should().Be(a.Length);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node.BlobId!, Ct);
        blob!.Sha256.Should().Be(Sha256Hex(a));
        blob.Md5.Should().Be(Md5Hex(a));
        blob.ETag.Should().Be($"\"{Md5Hex(a)}\"");
        blob.Size.Should().Be(a.Length);
        blob.PartitionId.Should().Be(partition.Id);
        blob.HolderNodeId.Should().Be(node.Id);
        blob.ProviderRef.Should().Be("vol/a.txt");
        blob.VerifyStatus.Should().Be(VerifyStatus.Ok);

        // used_bytes is recomputed from the blobs rather than accumulated as the walk goes.
        var stored = await ((IPartitionRepository)harness.Index).GetByIdAsync(partition.Id, Ct);
        stored!.UsedBytes.Should().Be(a.Length + b.Length);

        NoDeletes(adapter);
    }

    [Theory]
    [InlineData(true, true, 0)]   // Drive-style: both hashes in the listing, nothing to read
    [InlineData(true, false, 1)]  // md5 only: the SHA-256 still has to be computed
    [InlineData(false, true, 1)]  // sha only: the MD5 is needed for the ETag
    [InlineData(false, false, 1)] // no hashes at all
    public async Task An_import_reads_the_object_only_when_the_listing_leaves_a_hash_out(bool md5, bool sha256, int reads)
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var data = Bytes("the object under test");
        await PutAsync(adapter, "vol/a.txt", data);
        adapter.ReportsMd5 = md5;
        adapter.ReportsSha256 = sha256;
        adapter.Calls.Clear();

        (await RunAsync(harness, partition)).Imported.Should().Be(1);

        adapter.Calls.Count(c => c.StartsWith("read ", StringComparison.Ordinal)).Should().Be(reads);

        // However the hashes were obtained, they are the object's own.
        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node!.BlobId!, Ct);
        blob!.Sha256.Should().Be(Sha256Hex(data));
        blob.Md5.Should().Be(Md5Hex(data));
    }

    // ── match and mismatch ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_second_rescan_matches_what_the_first_imported()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        await PutAsync(adapter, "vol/a.txt", Bytes("unchanged"));

        await RunAsync(harness, partition);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));
        var startedAt = harness.Clock.UtcNow;

        var report = await RunAsync(harness, partition);

        report.Matched.Should().Be(1);
        report.Imported.Should().Be(0);
        report.Missing.Should().Be(0);

        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node!.BlobId!, Ct);
        blob!.LastVerifiedAt.Should().Be(startedAt);
        blob.VerifyStatus.Should().Be(VerifyStatus.Ok);

        NoDeletes(adapter);
    }

    [Fact]
    public async Task An_object_whose_length_changed_behind_our_back_is_a_size_mismatch()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        await PutAsync(adapter, "vol/a.txt", Bytes("original"));
        await RunAsync(harness, partition);

        adapter.OverwriteObjectBytes(ProviderPath.Parse("vol/a.txt"), Bytes("a great deal longer than before"));

        var report = await RunAsync(harness, partition);

        report.Mismatched.Should().Be(1);
        report.Matched.Should().Be(0);
        report.Missing.Should().Be(0, "the object is still there; only its length disagrees");

        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node!.BlobId!, Ct);
        blob!.VerifyStatus.Should().Be(VerifyStatus.SizeMismatch);
        blob.VerifyDetail.Should().Contain("provider reports");
    }

    [Fact]
    public async Task An_object_whose_provider_hash_changed_is_a_hash_mismatch()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        // A provider with a checksum of its own (S3's md5 ETag), so the two sides name the same algorithm.
        adapter.StatProviderHashKind = "md5";
        await PutAsync(adapter, "vol/a.txt", Bytes("original"));
        await RunAsync(harness, partition);

        adapter.StatProviderHashOverride = "00000000000000000000000000000000";

        var report = await RunAsync(harness, partition);

        report.Mismatched.Should().Be(1);
        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node!.BlobId!, Ct);
        blob!.VerifyStatus.Should().Be(VerifyStatus.HashMismatch);
    }

    // ── missing ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_blob_whose_object_is_gone_is_flagged_and_its_file_stays_listed()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        await PutAsync(adapter, "vol/a.txt", Bytes("about to vanish"));
        await RunAsync(harness, partition);

        await adapter.DeleteAsync(new ProviderRef("vol/a.txt"), Ct);
        adapter.Calls.Clear();
        harness.Clock.Advance(TimeSpan.FromMinutes(5));

        var report = await RunAsync(harness, partition);

        report.Missing.Should().Be(1);
        report.Imported.Should().Be(0);

        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct);
        node!.State.Should().Be(NodeState.Live, "a rescan never deletes an index entry");

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node.BlobId!, Ct);
        blob!.VerifyStatus.Should().Be(VerifyStatus.Missing);

        (await ListNamesAsync(harness, "/vol")).Should().Contain("a.txt");
        NoDeletes(adapter);
    }

    [Fact]
    public async Task Adopting_missing_as_deleted_hides_the_file_and_keeps_the_damage_on_the_blob()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        await PutAsync(adapter, "vol/a.txt", Bytes("about to vanish"));
        await RunAsync(harness, partition);

        await adapter.DeleteAsync(new ProviderRef("vol/a.txt"), Ct);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));

        var report = await RunAsync(harness, partition, adoptMissingAsDeleted: true);

        report.Missing.Should().Be(1);
        (await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/a.txt"), Ct)).Should().BeNull();
        (await ListNamesAsync(harness, "/vol")).Should().NotContain("a.txt");

        var blobs = await ((IBlobRepository)harness.Index).ListByVerifyStatusAsync([VerifyStatus.Missing], partition.Id, null, 10, Ct);
        blobs.Items.Should().HaveCount(1, "the damage is still what an operator has to see");
    }

    [Fact]
    public async Task A_blob_committed_after_the_walk_began_is_never_flagged_missing()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        // A rescan takes no path locks (FS §11), so uploads run alongside it BY DESIGN. This is one that
        // committed after the walk's listing was taken: its rows exist, its object was never in the walk's
        // reach, and it is not missing — it is newer than the question.
        var data = Bytes("committed mid-rescan");
        var node = await SeedLiveFileAsync(
            harness, partition, "/vol/fresh.bin", data, createdAt: harness.Clock.UtcNow + TimeSpan.FromMinutes(1));

        var report = await RunAsync(harness, partition, adoptMissingAsDeleted: true);

        report.Missing.Should().Be(0);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(node.BlobId!, Ct);
        blob!.VerifyStatus.Should().Be(VerifyStatus.Ok);

        var live = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/fresh.bin"), Ct);
        live.Should().NotBeNull("adopting missing objects must not hide a file that was just uploaded");
        live!.State.Should().Be(NodeState.Live);

        // And the next rescan, which does meet the object, matches it rather than importing a second copy.
        await PutAsync(adapter, "vol/fresh.bin", data);
        harness.Clock.Advance(TimeSpan.FromMinutes(5));

        var second = await RunAsync(harness, partition);

        second.Imported.Should().Be(0);
        second.Matched.Should().Be(1);
        second.Missing.Should().Be(0);
        (await ((INodeRepository)harness.Index).ListByBlobAsync(node.BlobId!, Ct)).Should().ContainSingle();
        (await ((IPartitionRepository)harness.Index).CountBlobsAsync(partition.Id, Ct)).Should().Be(1);
    }

    // ── conflict ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_object_at_a_path_that_is_live_elsewhere_is_trashed_as_an_import_conflict()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        var other = harness.AddPartition("b", new InMemoryAdapter(), provider: OtherProvider);

        var owner = await SeedLiveFileAsync(harness, other, "/vol/c.txt", Bytes("the file that was here first"));
        var found = Bytes("the object the provider turned up with");
        await PutAsync(adapter, "vol/c.txt", found);
        adapter.Calls.Clear();

        var report = await RunAsync(harness, partition);

        report.Conflicts.Should().Be(1);
        report.Imported.Should().Be(0);

        // The live node on the other partition is untouched.
        var live = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/c.txt"), Ct);
        live!.Id.Should().Be(owner.Id);

        // The found object moved into a trash slot of its own, sidecar and all.
        var trashed = (await ((INodeRepository)harness.Index).ListTrashedAsync(null, 10, null, Ct)).Items.Single();
        trashed.TrashReason.Should().Be(TrashReasons.ImportConflict);
        trashed.TrashOriginalPath.Should().Be("/vol/c.txt");

        var slot = $".psps-trash/{trashed.Id}/c.txt";
        adapter.Objects.Should().ContainKey(slot);
        adapter.Objects.Should().NotContainKey("vol/c.txt");

        var sidecar = TrashSidecar.FromJson(Encoding.UTF8.GetString(adapter.Objects[$".psps-trash/{trashed.Id}/.psps-meta.json"]));
        sidecar!.Reason.Should().Be(TrashReasons.ImportConflict);
        sidecar.OriginalPath.Should().Be("/vol/c.txt");
        sidecar.Sha256.Should().Be(Sha256Hex(found));

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(trashed.BlobId!, Ct);
        blob!.ProviderRef.Should().Be(slot);
        blob.PartitionId.Should().Be(partition.Id);

        NoDeletes(adapter);
    }

    // ── trash ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_trash_slot_the_index_still_knows_is_matched_not_rebuilt()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var data = Bytes("deleted a while ago");
        var trashedNode = await SeedTrashedFileAsync(harness, partition, adapter, "/vol/x.txt", data);

        var report = await RunAsync(harness, partition);

        report.Matched.Should().Be(1);
        report.TrashRebuilt.Should().Be(0);
        report.Imported.Should().Be(0);
        report.Skipped.Should().Be(0, "the sidecar is not an object of its own");
        report.Missing.Should().Be(0);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(trashedNode.BlobId!, Ct);
        blob!.VerifyStatus.Should().Be(VerifyStatus.Ok);
        NoDeletes(adapter);
    }

    [Fact]
    public async Task A_trash_slot_the_index_lost_is_rebuilt_from_its_sidecar()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var nodeId = Id.New(Id.Node);
        var data = Bytes("deleted before the index was lost");
        var trashedAt = harness.Clock.UtcNow - TimeSpan.FromDays(2);
        await PutAsync(adapter, $".psps-trash/{nodeId}/y.txt", data);
        await PutSidecarAsync(adapter, nodeId, new TrashSidecar("/vol/y.txt", TrashReasons.Delete, trashedAt, Sha256Hex(data), data.Length));
        adapter.Calls.Clear();

        var report = await RunAsync(harness, partition);

        report.TrashRebuilt.Should().Be(1);
        report.Imported.Should().Be(0);
        report.Skipped.Should().Be(0);

        var rebuilt = await ((INodeRepository)harness.Index).GetTrashedByIdAsync(nodeId, Ct);
        rebuilt.Should().NotBeNull("the slot's own id is what keeps the object's location valid");
        rebuilt!.TrashOriginalPath.Should().Be("/vol/y.txt");
        rebuilt.TrashReason.Should().Be(TrashReasons.Delete);
        rebuilt.TrashedAt.Should().Be(trashedAt);
        rebuilt.Size.Should().Be(data.Length);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(rebuilt.BlobId!, Ct);
        blob!.Sha256.Should().Be(Sha256Hex(data));
        blob.Size.Should().Be(data.Length);
        blob.PartitionId.Should().Be(partition.Id);
        blob.ProviderRef.Should().Be($".psps-trash/{nodeId}/y.txt");

        NoDeletes(adapter);
    }

    [Fact]
    public async Task A_trash_slot_with_no_sidecar_is_skipped_and_said_so()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var nodeId = Id.New(Id.Node);
        await PutAsync(adapter, $".psps-trash/{nodeId}/orphan.txt", Bytes("nothing describes me"));

        var report = await RunAsync(harness, partition);

        report.Skipped.Should().Be(1);
        report.TrashRebuilt.Should().Be(0);
        harness.RescanLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains(nodeId, StringComparison.Ordinal));
        NoDeletes(adapter);
    }

    // ── reserved names ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Index_snapshots_are_stepped_over_entirely()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        await PutAsync(adapter, $"{IndexPaths.Prefix}/{IndexPaths.SnapshotName(harness.Clock.UtcNow)}", Bytes("gzipped index"));

        var report = await RunAsync(harness, partition);

        report.Should().Be(RescanReport.Empty);
        NoDeletes(adapter);
    }

    [Fact]
    public async Task An_abandoned_upload_temporary_is_counted_and_handed_to_upload_cleanup()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var old = harness.Clock.UtcNow - harness.Settings.Current.Upload.SessionTtl - TimeSpan.FromMinutes(1);
        await PutAsync(adapter, $"vol/{TempObjectCleanup.NamePrefix}{Ulid.NewString()}-a", Bytes("abandoned"), old);
        await PutAsync(adapter, $"vol/{TempObjectCleanup.NamePrefix}{Ulid.NewString()}-b", Bytes("abandoned too"), old);
        adapter.Calls.Clear();

        var report = await RunAsync(harness, partition);

        report.StaleTemporaries.Should().Be(2);
        report.Imported.Should().Be(0, "a temporary is not a user file");

        var cleanups = await harness.Jobs.ListAsync(null, JobKinds.UploadCleanup, null, 10, Ct);
        cleanups.Items.Should().HaveCount(1, "one job per rescan, however many temporaries it found");

        NoDeletes(adapter);
    }

    [Fact]
    public async Task A_young_temporary_a_claimed_one_and_one_of_unknown_age_are_left_alone()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        var old = harness.Clock.UtcNow - harness.Settings.Current.Upload.SessionTtl - TimeSpan.FromMinutes(1);
        var young = $"vol/{TempObjectCleanup.NamePrefix}{Ulid.NewString()}-young";
        var claimed = $"vol/{TempObjectCleanup.NamePrefix}{Ulid.NewString()}-claimed";

        await PutAsync(adapter, young, Bytes("still in flight"), harness.Clock.UtcNow);
        await PutAsync(adapter, claimed, Bytes("an uploads row owns this"), old);
        await SeedUploadAsync(harness, partition, claimed);

        (await RunAsync(harness, partition)).StaleTemporaries.Should().Be(0);

        // Same objects, from a provider that will not say how old anything is.
        adapter.ReportsModified = false;
        await SeedUploadAsync(harness, partition, claimed);
        (await RunAsync(harness, partition)).StaleTemporaries.Should().Be(0, "unknown age is not old age");

        (await harness.Jobs.ListAsync(null, JobKinds.UploadCleanup, null, 10, Ct)).Items.Should().BeEmpty();
    }

    // ── names the virtual tree cannot hold ───────────────────────────────────────────────────────────

    [Fact]
    public async Task A_top_level_folder_that_is_not_a_bucket_name_is_skipped_with_the_reason()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        await PutAsync(adapter, "Bad Name!/x", Bytes("unaddressable"));

        var report = await RunAsync(harness, partition);

        report.Skipped.Should().Be(1);
        report.Imported.Should().Be(0);
        harness.RescanLog.Entries.Should().Contain(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("InvalidVolumeName", StringComparison.Ordinal));
        NoDeletes(adapter);
    }

    [Fact]
    public async Task A_decomposed_name_is_imported_under_its_composed_form()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);

        const string Composed = "café.txt";
        var decomposed = Composed.Normalize(NormalizationForm.FormD);
        decomposed.Should().NotBe(Composed);

        await PutAsync(adapter, "vol/" + decomposed, Bytes("naïve"));

        (await RunAsync(harness, partition)).Imported.Should().Be(1);

        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse("/vol/" + Composed), Ct);
        node.Should().NotBeNull();
        node!.Path.Should().Be("/vol/" + Composed, "the index stores one spelling of a name (ADR-0015)");
    }

    /// <summary>A rescan holds no path locks, so an overwrite or a migration commits while it walks. The
    /// verdict it decided from the row it read is therefore written by compare-and-update on the identity it
    /// verified (partition, holder, provider ref): a blob that moved in the meantime is counted
    /// <c>skipped</c> and left exactly as the writer that moved it left it. Stamping the walk's snapshot back
    /// would re-point a live blob at the object the migration abandoned, and a later purge of that row's
    /// trashed node would then delete the wrong object.</summary>
    [Fact]
    public async Task A_verdict_is_not_stamped_onto_a_blob_that_moved_while_the_walk_read_it()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        var other = harness.AddPartition("b", new InMemoryAdapter(), provider: OtherProvider);

        var data = Bytes("still on the provider");
        await PutAsync(adapter, "vol/a.txt", data);
        var node = await SeedLiveFileAsync(harness, partition, "/vol/a.txt", data);
        var blobId = node.BlobId!;

        // The migration commits between the walk's read of the row and the write of its verdict.
        var repointed = false;
        harness.Index.BeforeBlobWrite = id =>
        {
            if (!repointed && string.Equals(id, blobId, StringComparison.Ordinal))
            {
                repointed = true;
                harness.Index.RepointBlob(blobId, partitionId: other.Id, providerRef: "vol/moved.txt");
            }
        };

        var report = await RunAsync(harness, partition);

        repointed.Should().BeTrue("the rescan did reach the verdict write");
        report.Skipped.Should().Be(1);
        report.Matched.Should().Be(0);
        report.Mismatched.Should().Be(0);

        var stored = await ((IBlobRepository)harness.Index).GetByIdAsync(blobId, Ct);
        stored!.PartitionId.Should().Be(other.Id, "the row belongs to the writer that moved it");
        stored.ProviderRef.Should().Be("vol/moved.txt");
        stored.LastVerifiedAt.Should().BeNull("a moved blob is skipped, never stamped");
        stored.VerifyDetail.Should().BeNull();

        NoDeletes(adapter);
    }

    // ── used_bytes ──────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_used_bytes_figure_that_drifted_is_corrected_and_warned_about()
    {
        using var harness = NewHarness();
        var adapter = new InMemoryAdapter();
        var partition = harness.AddPartition("a", adapter, usedBytes: 999);

        (await RunAsync(harness, partition)).Imported.Should().Be(0);

        (await ((IPartitionRepository)harness.Index).GetByIdAsync(partition.Id, Ct))!.UsedBytes.Should().Be(0);
        harness.RescanLog.Entries.Should().Contain(e =>
            e.Level == LogLevel.Warning
            && e.Message.Contains("999", StringComparison.Ordinal)
            && e.Message.Contains("used_bytes", StringComparison.Ordinal));
    }

    // ── the whole thing at once ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task One_walk_over_every_case_deletes_nothing()
    {
        using var harness = NewHarness();
        var (partition, adapter) = Seed(harness);
        var other = harness.AddPartition("b", new InMemoryAdapter(), provider: OtherProvider);

        await SeedLiveFileAsync(harness, other, "/vol/c.txt", Bytes("first here"));
        await SeedTrashedFileAsync(harness, partition, adapter, "/vol/known.txt", Bytes("known trash"));

        var lost = Id.New(Id.Node);
        var lostData = Bytes("lost trash");
        await PutAsync(adapter, $".psps-trash/{lost}/lost.txt", lostData);
        await PutSidecarAsync(adapter, lost, new TrashSidecar("/vol/lost.txt", TrashReasons.Delete, harness.Clock.UtcNow, Sha256Hex(lostData), lostData.Length));

        await PutAsync(adapter, "vol/a.txt", Bytes("import me"));
        await PutAsync(adapter, "vol/c.txt", Bytes("conflict with me"));
        await PutAsync(adapter, "Bad Name!/x", Bytes("skip me"));
        await PutAsync(
            adapter,
            $"vol/{TempObjectCleanup.NamePrefix}{Ulid.NewString()}-t",
            Bytes("sweep me"),
            harness.Clock.UtcNow - harness.Settings.Current.Upload.SessionTtl - TimeSpan.FromMinutes(1));
        adapter.Calls.Clear();

        var report = await RunAsync(harness, partition);

        report.Imported.Should().Be(1);
        report.Conflicts.Should().Be(1);
        report.TrashRebuilt.Should().Be(1);
        report.Matched.Should().Be(1);
        report.StaleTemporaries.Should().Be(1);
        report.Skipped.Should().Be(1);
        report.Missing.Should().Be(0);

        NoDeletes(adapter);
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────

    private static ServiceTestHarness NewHarness() =>
        new(new FakeAdapterFactory(), new FakeAdapterFactory(OtherProvider));

    private static (Partition Partition, InMemoryAdapter Adapter) Seed(ServiceTestHarness harness)
    {
        var adapter = new InMemoryAdapter();
        return (harness.AddPartition("a", adapter), adapter);
    }

    /// <summary>One rescan, driven straight through the service with a real job row behind it.</summary>
    private static async Task<RescanReport> RunAsync(ServiceTestHarness harness, Partition partition, bool adoptMissingAsDeleted = false)
    {
        var parameters = new RescanParams(partition.Id, adoptMissingAsDeleted);
        var job = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Rescan, parameters, [partition.Id], []), Ct);
        return await harness.Rescan.RunAsync(new JobContext(job, harness.Index, harness.Clock), parameters, Ct);
    }

    private static Task PutAsync(InMemoryAdapter adapter, string path, byte[] data, DateTimeOffset? mtime = null) =>
        adapter.PutAsync(ProviderPath.Parse(path), new MemoryStream(data), data.Length, new PutOptions(Mtime: mtime), Ct);

    private static Task PutSidecarAsync(InMemoryAdapter adapter, string nodeId, TrashSidecar sidecar) =>
        PutAsync(adapter, $"{TrashPaths.Prefix}/{nodeId}/{TrashPaths.SidecarName}", sidecar.ToJsonBytes());

    /// <summary>A live file the index knows about, written straight into the index: what "the path is
    /// already taken" looks like from the rescan's side.</summary>
    private static async Task<Node> SeedLiveFileAsync(
        ServiceTestHarness harness, Partition partition, string path, byte[] data, DateTimeOffset? createdAt = null)
    {
        var virtualPath = VirtualPath.Parse(path);
        var parent = await harness.Namespace.EnsureFolderAsync(virtualPath.Parent, Ct);
        var now = createdAt ?? harness.Clock.UtcNow;

        var node = new Node
        {
            Id = Id.New(Id.Node),
            ParentId = parent.Id,
            Name = virtualPath.Name,
            Kind = NodeKind.File,
            Path = virtualPath.Value,
            State = NodeState.Live,
            Size = data.Length,
            ContentType = "application/octet-stream",
            Mtime = now,
            CreatedAt = now,
            UpdatedAt = now,
            IsCanonical = true,
        };

        var blob = NewBlob(harness, partition, node.Id, data, virtualPath.ToProviderPath().Value);
        blob.CreatedAt = now;
        await AddFileAsync(harness, node, blob);
        return node;
    }

    /// <summary>A trashed file the index knows about, with its object and sidecar really in the slot.</summary>
    private static async Task<Node> SeedTrashedFileAsync(
        ServiceTestHarness harness, Partition partition, InMemoryAdapter adapter, string originalPath, byte[] data)
    {
        var virtualPath = VirtualPath.Parse(originalPath);
        var now = harness.Clock.UtcNow;
        var nodeId = Id.New(Id.Node);
        var slot = $"{TrashPaths.Prefix}/{nodeId}/{virtualPath.Name}";

        await PutAsync(adapter, slot, data);
        await PutSidecarAsync(adapter, nodeId, new TrashSidecar(virtualPath.Value, TrashReasons.Delete, now, Sha256Hex(data), data.Length));

        var node = new Node
        {
            Id = nodeId,
            ParentId = null,
            Name = virtualPath.Name,
            Kind = NodeKind.File,
            Path = virtualPath.Value,
            State = NodeState.Trashed,
            Size = data.Length,
            ContentType = "application/octet-stream",
            Mtime = now,
            CreatedAt = now,
            UpdatedAt = now,
            IsCanonical = true,
            TrashedAt = now,
            TrashOriginalPath = virtualPath.Value,
            TrashReason = TrashReasons.Delete,
            TrashProviderRef = slot,
        };

        await AddFileAsync(harness, node, NewBlob(harness, partition, nodeId, data, slot));
        return node;
    }

    private static Blob NewBlob(ServiceTestHarness harness, Partition partition, string holderNodeId, byte[] data, string providerRef) => new()
    {
        Id = Id.New(Id.Blob),
        Sha256 = Sha256Hex(data),
        Md5 = Md5Hex(data),
        Size = data.Length,
        ETag = $"\"{Md5Hex(data)}\"",
        PartitionId = partition.Id,
        ProviderRef = providerRef,
        HolderNodeId = holderNodeId,
        RefCount = 1,
        CreatedAt = harness.Clock.UtcNow,
    };

    private static async Task AddFileAsync(ServiceTestHarness harness, Node node, Blob blob)
    {
        await ((INodeRepository)harness.Index).AddAsync(node, Ct);
        await ((IBlobRepository)harness.Index).AddAsync(blob, Ct);
        node.BlobId = blob.Id;
        await ((INodeRepository)harness.Index).UpdateAsync(node, Ct);
    }

    /// <summary>An in-flight upload session whose temporary is <paramref name="tempPath"/> — the one thing
    /// that makes an old <c>.psps-upload-*</c> object somebody's rather than abandoned.</summary>
    private static Task SeedUploadAsync(ServiceTestHarness harness, Partition partition, string tempPath) =>
        ((IUploadRepository)harness.Index).AddAsync(
            new UploadRow
            {
                Id = Id.New(Id.Upload),
                Kind = "rest",
                Path = "/vol/in-flight.bin",
                PartitionId = partition.Id,
                PartSize = 8 * 1024 * 1024,
                HashState = [],
                ProviderSessionJson = "{}",
                ApiKeyId = Id.New(Id.ApiKey),
                TempPath = tempPath,
                CreatedAt = harness.Clock.UtcNow,
                LastActivityAt = harness.Clock.UtcNow,
                ExpiresAt = harness.Clock.UtcNow + TimeSpan.FromHours(1),
            },
            Ct);

    private static async Task<IReadOnlyList<string>> ListNamesAsync(ServiceTestHarness harness, string folder)
    {
        var node = await ((INodeRepository)harness.Index).GetLiveByPathAsync(VirtualPath.Parse(folder), Ct);
        var page = await ((INodeRepository)harness.Index).ListChildrenAsync(node!.Id, null, 100, Ct);
        return [.. page.Items.Select(child => child.Name)];
    }

    /// <summary>FS §7: a rescan is not on the list of code paths allowed to delete a provider object.</summary>
    private static void NoDeletes(InMemoryAdapter adapter) =>
        adapter.Calls.Should().NotContain(c =>
            c.StartsWith("delete ", StringComparison.Ordinal) || c.StartsWith("delete-folder-if-empty ", StringComparison.Ordinal));

    private static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string Md5Hex(byte[] data) => Convert.ToHexStringLower(MD5.HashData(data));
}

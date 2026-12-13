using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Hashing;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>What one blob's verification decides (FS §8.2, DS §8.7). Both levels answer with a
/// <see cref="VerifyStatus"/> and a detail an operator can act on, stamp the blob row, and NEVER write, move
/// or delete anything at the provider — the scrub reports damage, it does not repair it.</summary>
public sealed class IntegrityServiceTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    /// <summary>Uploads one file and hands back everything a verify takes: the blob, its holder node, the
    /// partition and that partition's fake adapter.</summary>
    private static async Task<Fixture> SeedAsync(ServiceTestHarness harness, string path = "/vol/a.bin", int length = 100, int seed = 1)
    {
        var partition = harness.AddPartition("A");
        var adapter = harness.AdapterFor(partition);
        var content = Payload(length, seed);
        var outcome = await TestSupport.UploadAsync(harness, path, content);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(outcome.Node.Node.BlobId!, Ct);
        var holder = await ((INodeRepository)harness.Index).GetByIdAsync(blob!.HolderNodeId, Ct);
        return new Fixture(harness, partition, adapter, blob, holder!, content);
    }

    private sealed record Fixture(
        ServiceTestHarness Harness,
        Partition Partition,
        InMemoryAdapter Adapter,
        Blob Blob,
        Node Holder,
        byte[] Content)
    {
        public Task<VerifyStatus?> MetadataAsync() =>
            Harness.Integrity.VerifyMetadataAsync(Blob, Holder, Partition, Adapter, Ct);

        public Task<VerifyStatus?> FullAsync() =>
            Harness.Integrity.VerifyFullAsync(Blob, Holder, Partition, Adapter, Ct);

        public Task<Blob?> StoredAsync() => ((IBlobRepository)Harness.Index).GetByIdAsync(Blob.Id, Ct);

        /// <summary>Makes the provider claim an MD5 the way Drive and single-part S3 do, and records the same
        /// value on the blob so the two are comparable.</summary>
        public async Task ClaimMd5Async()
        {
            Adapter.StatProviderHashKind = ProviderHashKinds.Md5;
            Blob.ProviderHashKind = ProviderHashKinds.Md5;
            Blob.ProviderHash = Blob.Md5;
            await ((IBlobRepository)Harness.Index).UpdateAsync(Blob, Ct);
        }
    }

    // ---- metadata ----

    [Fact]
    public async Task An_object_that_is_there_the_right_size_and_the_right_hash_is_ok()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.ClaimMd5Async();

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Ok);

        var stored = await f.StoredAsync();
        stored!.VerifyStatus.Should().Be(VerifyStatus.Ok);
        stored.VerifyDetail.Should().BeNull();
        stored.LastVerifiedAt.Should().Be(harness.Clock.UtcNow);
    }

    [Fact]
    public async Task An_object_the_provider_does_not_have_is_missing_and_the_detail_names_the_location()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.Adapter.DeleteAsync(new ProviderRef("vol/a.bin"), Ct);

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Missing);

        var stored = await f.StoredAsync();
        stored!.VerifyStatus.Should().Be(VerifyStatus.Missing);
        stored.VerifyDetail.Should().Be("object not found at vol/a.bin");
    }

    [Fact]
    public async Task A_size_the_provider_disagrees_about_is_a_size_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        f.Adapter.StatSizeOverride = 99;

        (await f.MetadataAsync()).Should().Be(VerifyStatus.SizeMismatch);

        (await f.StoredAsync())!.VerifyDetail.Should().Be("expected 100, provider reports 99");
    }

    [Fact]
    public async Task A_provider_hash_that_disagrees_is_a_hash_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.ClaimMd5Async();
        f.Adapter.StatProviderHashOverride = "deadbeef";

        (await f.MetadataAsync()).Should().Be(VerifyStatus.HashMismatch);

        (await f.StoredAsync())!.VerifyDetail.Should().Be($"md5 expected {f.Blob.Md5} got deadbeef");
    }

    /// <summary>LocalFs, and any other provider with no native checksum: <c>metadata</c> can only say the
    /// object is there and the right length, and says so rather than claiming a verification it did not
    /// make (FS §8.2 — <c>full</c> is the level that catches corruption there).</summary>
    [Fact]
    public async Task A_provider_with_no_hash_of_its_own_verifies_size_only()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Ok);

        (await f.StoredAsync())!.VerifyDetail.Should().Be("size only");
    }

    [Fact]
    public async Task Hashes_of_different_kinds_are_never_compared()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.ClaimMd5Async();

        // The blob remembers an md5 (it was uploaded elsewhere); this provider speaks quickxor. Two different
        // algorithms over the same bytes are different strings, so comparing them would flag every blob.
        f.Adapter.StatProviderHashKind = ProviderHashKinds.QuickXor;

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Ok);

        (await f.StoredAsync())!.VerifyDetail.Should().Be("size only");
    }

    [Fact]
    public async Task A_provider_that_cannot_be_reached_is_unverifiable_rather_than_a_failure()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        f.Adapter.ThrowOn = (op, _) => op == "stat" ? new StorageUnavailableException("fake", "provider is down") : null;

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Unverifiable);

        (await f.StoredAsync())!.VerifyDetail.Should().Contain("provider is down");
    }

    /// <summary>A pass that could only confirm existence and length has said nothing about the CONTENT, so it
    /// must not overrule a pass that did. Remediation is manual (FS §8.2): a weekly size-only sweep that reset
    /// the verdict would erase the finding from <c>psps integrity list</c> before anyone acted on it.</summary>
    [Fact]
    public async Task A_size_only_check_never_clears_a_hash_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        // A full pass found the bytes wrong.
        var corrupt = (byte[])f.Content.Clone();
        corrupt[7] ^= 0xFF;
        f.Adapter.OverwriteObjectBytes(ProviderPath.Parse("vol/a.bin"), corrupt);
        (await f.FullAsync()).Should().Be(VerifyStatus.HashMismatch);
        var found = (await f.StoredAsync())!;
        var detail = found.VerifyDetail;
        harness.Clock.Advance(TimeSpan.FromDays(7));

        // A week later the cheap sweep comes round. The provider still has no hash of its own, and the object
        // is still there at the right length — which says nothing at all about the bytes.
        (await f.MetadataAsync()).Should().Be(VerifyStatus.HashMismatch);

        var stored = await f.StoredAsync();
        stored!.VerifyStatus.Should().Be(VerifyStatus.HashMismatch);
        stored.LastVerifiedAt.Should().Be(harness.Clock.UtcNow, "the re-check still happened");
        stored.VerifyDetail.Should().Be($"{detail} (size only re-check)");
    }

    [Fact]
    public async Task Re_checking_a_hash_mismatch_size_only_twice_does_not_grow_the_detail()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        var corrupt = (byte[])f.Content.Clone();
        corrupt[7] ^= 0xFF;
        f.Adapter.OverwriteObjectBytes(ProviderPath.Parse("vol/a.bin"), corrupt);
        await f.FullAsync();

        await f.MetadataAsync();
        var once = (await f.StoredAsync())!.VerifyDetail;
        await f.MetadataAsync();

        (await f.StoredAsync())!.VerifyDetail.Should().Be(once, "a weekly sweep must not grow the note weekly");
    }

    /// <summary>The other half of the rule: a pass that DID look at the content may clear the finding.</summary>
    [Fact]
    public async Task A_comparable_provider_hash_that_agrees_clears_a_hash_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.ClaimMd5Async();

        f.Adapter.StatProviderHashOverride = "deadbeef";
        (await f.MetadataAsync()).Should().Be(VerifyStatus.HashMismatch);

        // The operator re-uploaded the file, so the provider now reports the hash the index expects.
        f.Adapter.StatProviderHashOverride = null;

        (await f.MetadataAsync()).Should().Be(VerifyStatus.Ok);

        var stored = await f.StoredAsync();
        stored!.VerifyStatus.Should().Be(VerifyStatus.Ok);
        stored.VerifyDetail.Should().BeNull();
    }

    /// <summary>Existence and length are exactly what a size-only pass DOES verify, so those findings are its
    /// to clear.</summary>
    [Fact]
    public async Task A_size_only_check_does_clear_a_missing_or_a_size_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        f.Adapter.StatSizeOverride = 99;
        (await f.MetadataAsync()).Should().Be(VerifyStatus.SizeMismatch);

        f.Adapter.StatSizeOverride = null;
        (await f.MetadataAsync()).Should().Be(VerifyStatus.Ok);
        (await f.StoredAsync())!.VerifyDetail.Should().Be("size only");
    }

    [Fact]
    public async Task A_trashed_holder_is_stat_ed_in_its_trash_slot()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/a.bin"), recursive: false, permanent: false, Ct);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(f.Blob.Id, Ct);
        var holder = await ((INodeRepository)harness.Index).GetByIdAsync(blob!.HolderNodeId, Ct);
        holder!.State.Should().Be(NodeState.Trashed);

        f.Adapter.Calls.Clear();
        var status = await harness.Integrity.VerifyMetadataAsync(blob, holder, f.Partition, f.Adapter, Ct);

        status.Should().Be(VerifyStatus.Ok);
        f.Adapter.Calls.Should().Contain($"stat .psps-trash/{holder.Id}/a.bin");
    }

    // ---- full ----

    [Fact]
    public async Task A_full_verify_of_intact_bytes_is_ok()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        (await f.FullAsync()).Should().Be(VerifyStatus.Ok);

        var stored = await f.StoredAsync();
        stored!.VerifyStatus.Should().Be(VerifyStatus.Ok);
        stored.VerifyDetail.Should().BeNull();
        stored.LastVerifiedAt.Should().Be(harness.Clock.UtcNow);
    }

    [Fact]
    public async Task One_flipped_byte_is_a_hash_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        var corrupt = (byte[])f.Content.Clone();
        corrupt[50] ^= 0xFF;
        f.Adapter.OverwriteObjectBytes(ProviderPath.Parse("vol/a.bin"), corrupt);

        (await f.FullAsync()).Should().Be(VerifyStatus.HashMismatch);

        (await f.StoredAsync())!.VerifyDetail.Should().StartWith($"sha256 expected {f.Blob.Sha256} got ");
    }

    [Fact]
    public async Task A_short_read_is_a_size_mismatch()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        f.Adapter.TruncateReadsTo = 40;

        (await f.FullAsync()).Should().Be(VerifyStatus.SizeMismatch);

        (await f.StoredAsync())!.VerifyDetail.Should().Be("expected 100, provider reports 40");
    }

    /// <summary>The full pass has the bytes in its hands, so it is the one chance to learn the provider hash
    /// a blob was never given — a blob uploaded to a provider that reported none, or migrated from one.</summary>
    [Fact]
    public async Task A_full_pass_fills_in_a_provider_hash_the_blob_never_had()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        // A provider that speaks quickxor and nothing else, the way OneDrive does.
        f.Adapter.Capabilities = (f.Adapter.Capabilities & ~AdapterCapabilities.ProviderMd5) | AdapterCapabilities.ProviderQuickXor;
        f.Blob.ProviderHashKind.Should().BeNull();

        var quickXor = new QuickXorHash();
        quickXor.Append(f.Content);

        (await f.FullAsync()).Should().Be(VerifyStatus.Ok);

        var stored = await f.StoredAsync();
        stored!.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        stored.ProviderHash.Should().Be(quickXor.FinishBase64());
    }

    [Fact]
    public async Task A_full_pass_leaves_a_provider_hash_the_blob_already_had_alone()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await f.ClaimMd5Async();
        f.Adapter.Capabilities |= AdapterCapabilities.ProviderQuickXor;

        (await f.FullAsync()).Should().Be(VerifyStatus.Ok);

        var stored = await f.StoredAsync();
        stored!.ProviderHashKind.Should().Be(ProviderHashKinds.Md5);
        stored.ProviderHash.Should().Be(f.Blob.Md5);
    }

    [Fact]
    public async Task Neither_level_writes_moves_or_deletes_anything_at_the_provider()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        f.Adapter.Calls.Clear();

        await f.MetadataAsync();
        await f.FullAsync();

        f.Adapter.Calls.Should().OnlyContain(call => call.StartsWith("stat ", StringComparison.Ordinal) || call.StartsWith("read ", StringComparison.Ordinal));
    }

    // ---- the row the verdict lands on ----

    /// <summary>A scrub declares no partitions, so it runs BESIDE a drain, and a drain that commits and
    /// deletes its source mid-stat would otherwise make this pass declare a healthy, freshly-migrated blob
    /// <c>missing</c>. The verdict is written by compare-and-update on the identity that was verified
    /// (partition, holder, provider ref); a row that moved under the check is left alone.</summary>
    [Fact]
    public async Task A_verdict_is_not_stamped_onto_a_blob_whose_row_moved_under_the_check()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        // The drain committed and deleted the source: the object this stat asked about is gone, and the row
        // now names the copy on the target.
        await f.Adapter.DeleteAsync(new ProviderRef("vol/a.bin"), Ct);

        var repointed = false;
        harness.Index.BeforeBlobWrite = id =>
        {
            if (!repointed && string.Equals(id, f.Blob.Id, StringComparison.Ordinal))
            {
                repointed = true;
                harness.Index.RepointBlob(id, providerRef: "vol/a.bin#migrated");
            }
        };

        await f.MetadataAsync();

        repointed.Should().BeTrue("the verify did reach the verdict write");

        var stored = await f.StoredAsync();
        stored!.ProviderRef.Should().Be("vol/a.bin#migrated", "the row belongs to the migration that moved it");
        stored.VerifyStatus.Should().Be(VerifyStatus.Ok, "a blob that moved is never stamped missing");
        stored.LastVerifiedAt.Should().BeNull();
    }

    /// <summary>The same rule for the <c>size only</c> stamp, which has its own write path.</summary>
    [Fact]
    public async Task A_size_only_stamp_is_not_written_onto_a_blob_whose_row_moved_under_the_check()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);

        var repointed = false;
        harness.Index.BeforeBlobWrite = id =>
        {
            if (!repointed && string.Equals(id, f.Blob.Id, StringComparison.Ordinal))
            {
                repointed = true;
                harness.Index.RepointBlob(id, providerRef: "vol/a.bin#migrated");
            }
        };

        await f.MetadataAsync();

        repointed.Should().BeTrue("the verify did reach the verdict write");

        var stored = await f.StoredAsync();
        stored!.ProviderRef.Should().Be("vol/a.bin#migrated");
        stored.LastVerifiedAt.Should().BeNull("a moved blob is skipped, never stamped");
        stored.VerifyDetail.Should().BeNull();
    }

    // ---- issues and counts ----

    [Fact]
    public async Task ListIssuesAsync_returns_non_ok_blobs_with_every_path_that_references_them()
    {
        using var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("A");
        var adapter = harness.AdapterFor(partition);

        var content = Payload(200, seed: 9);
        await TestSupport.UploadAsync(harness, "/vol/one.bin", content);
        await TestSupport.UploadAsync(harness, "/vol/two.bin", content);
        var other = await TestSupport.UploadAsync(harness, "/vol/healthy.bin", Payload(50, seed: 10));

        var shared = await ((IBlobRepository)harness.Index).FindLiveAsync(
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)), content.Length, Ct);
        shared!.RefCount.Should().Be(2, "both uploads share one blob");

        await adapter.DeleteAsync(new ProviderRef("vol/one.bin"), Ct);
        var holder = await ((INodeRepository)harness.Index).GetByIdAsync(shared.HolderNodeId, Ct);
        await harness.Integrity.VerifyMetadataAsync(shared, holder!, partition, adapter, Ct);

        var page = await harness.Integrity.ListIssuesAsync(null, null, 10, Ct);

        var issue = page.Items.Should().ContainSingle().Subject;
        issue.Blob.Id.Should().Be(shared.Id);
        issue.Partition!.Name.Should().Be("A");
        issue.Paths.Should().BeEquivalentTo(["/vol/one.bin", "/vol/two.bin"]);
        page.Items.Should().NotContain(i => i.Blob.Id == other.Node.Node.BlobId);
    }

    [Fact]
    public async Task ListIssuesAsync_marks_a_trashed_reference_as_trash_and_filters_by_partition()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("A");
        var elsewhere = harness.AddPartition("B", new InMemoryAdapter());
        var adapter = harness.AdapterFor(partition);

        var outcome = await TestSupport.UploadAsync(harness, "/vol/gone.bin", Payload(64, seed: 11));
        await harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/gone.bin"), recursive: false, permanent: false, Ct);

        var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(outcome.Node.Node.BlobId!, Ct);
        var holder = await ((INodeRepository)harness.Index).GetByIdAsync(blob!.HolderNodeId, Ct);
        adapter.ThrowOn = (op, _) => op == "stat" ? new StorageUnavailableException("fake", "down") : null;
        await harness.Integrity.VerifyMetadataAsync(blob, holder!, partition, adapter, Ct);

        var mine = await harness.Integrity.ListIssuesAsync(partition.Id, null, 10, Ct);
        mine.Items.Should().ContainSingle().Which.Paths.Should().Equal("/vol/gone.bin (trash)");

        var theirs = await harness.Integrity.ListIssuesAsync(elsewhere.Id, null, 10, Ct);
        theirs.Items.Should().BeEmpty("the damaged blob is not on B");
    }

    [Fact]
    public async Task ListIssuesAsync_pages_with_a_cursor()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("A");
        var adapter = harness.AdapterFor(partition);

        for (var i = 0; i < 3; i++)
        {
            var outcome = await TestSupport.UploadAsync(harness, $"/vol/f{i}.bin", Payload(32, seed: 20 + i));
            var blob = await ((IBlobRepository)harness.Index).GetByIdAsync(outcome.Node.Node.BlobId!, Ct);
            var holder = await ((INodeRepository)harness.Index).GetByIdAsync(blob!.HolderNodeId, Ct);
            await adapter.DeleteAsync(new ProviderRef($"vol/f{i}.bin"), Ct);
            await harness.Integrity.VerifyMetadataAsync(blob, holder!, partition, adapter, Ct);
        }

        var first = await harness.Integrity.ListIssuesAsync(null, null, 2, Ct);
        first.Items.Should().HaveCount(2);
        first.NextCursor.Should().NotBeNull();

        var second = await harness.Integrity.ListIssuesAsync(null, first.NextCursor, 2, Ct);
        second.Items.Should().ContainSingle();
        second.Items[0].Blob.Id.Should().NotBe(first.Items[0].Blob.Id);
    }

    [Fact]
    public async Task CountsAsync_matches_what_the_repository_holds()
    {
        using var harness = new ServiceTestHarness();
        var f = await SeedAsync(harness);
        await TestSupport.UploadAsync(harness, "/vol/b.bin", Payload(80, seed: 30));

        await f.Adapter.DeleteAsync(new ProviderRef("vol/a.bin"), Ct);
        await f.MetadataAsync();

        var counts = await harness.Integrity.CountsAsync(Ct);

        counts.Should().Be(new IntegrityCounts(Ok: 1, Missing: 1, SizeMismatch: 0, HashMismatch: 0, Unverifiable: 0));
    }
}

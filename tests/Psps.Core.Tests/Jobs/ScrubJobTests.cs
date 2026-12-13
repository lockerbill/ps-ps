using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>scrub</c> job (FS §8.2, DS §8.7): the walk, the checkpoint, the sample and the two things
/// it must never do — touch a provider object, or fail a whole sweep over one damaged row.</summary>
public sealed class ScrubJobTests
{
    private const string AProvider = "fake";
    private const string BProvider = "fake-b";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceTestHarness NewHarness() =>
        new(new FakeAdapterFactory(AProvider), new FakeAdapterFactory(BProvider));

    private static byte[] Payload(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static ScrubResult ResultOf(Job job) => JsonSerializer.Deserialize<ScrubResult>(job.ResultJson!)!;

    private static ScrubCheckpoint CheckpointOf(Job job) => JsonSerializer.Deserialize<ScrubCheckpoint>(job.CheckpointJson!)!;

    private static Task<Job> EnqueueAsync(ServiceTestHarness harness, ScrubParams parameters) =>
        harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Scrub, parameters, [], []), Ct);

    /// <summary>Five files on A and two on B, uploaded before either partition is touched.</summary>
    private static async Task<(Partition A, Partition B)> SeedAsync(ServiceTestHarness harness)
    {
        var a = harness.AddPartition("A", provider: AProvider);
        var b = harness.AddPartition("B", provider: BProvider);

        for (var i = 0; i < 5; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/a{i}.bin", Payload(64, seed: 100 + i), partitionOverride: "A");
        }

        for (var i = 0; i < 2; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/b{i}.bin", Payload(64, seed: 200 + i), partitionOverride: "B");
        }

        return (a, b);
    }

    private static async Task<IReadOnlyList<Blob>> BlobsOnAsync(ServiceTestHarness harness, string partitionId)
    {
        var found = new List<Blob>();
        await foreach (var blob in ((IBlobRepository)harness.Index).StreamByPartitionAsync(partitionId, null, Ct))
        {
            found.Add(blob);
        }

        return found;
    }

    [Fact]
    public async Task A_metadata_scrub_verifies_every_blob_and_skips_the_ones_on_a_disabled_partition()
    {
        using var harness = NewHarness();
        var (a, b) = await SeedAsync(harness);
        await ((IPartitionRepository)harness.Index).SetStateAsync(b.Id, PartitionState.Disabled, null, Ct);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Metadata, null, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Succeeded, job.Error);
        var result = ResultOf(job);
        result.Checked.Should().Be(5);
        result.Ok.Should().Be(5);
        result.Skipped.Should().Be(2);
        (result.Ok + result.Missing + result.SizeMismatch + result.HashMismatch + result.Unverifiable)
            .Should().Be(result.Checked, "every checked blob got exactly one verdict");

        (await BlobsOnAsync(harness, a.Id)).Should().OnlyContain(blob => blob.LastVerifiedAt != null);
        (await BlobsOnAsync(harness, b.Id)).Should().OnlyContain(blob => blob.LastVerifiedAt == null,
            "a partition that is switched off is not evidence about its blobs");
    }

    [Fact]
    public async Task The_checkpoint_names_the_last_blob_finished()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Metadata, a.Id, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        var last = (await BlobsOnAsync(harness, a.Id)).OrderBy(blob => blob.Id, StringComparer.Ordinal).Last();
        var checkpoint = CheckpointOf(job);
        checkpoint.LastBlobId.Should().Be(last.Id);
        checkpoint.Checked.Should().Be(5);
    }

    [Fact]
    public async Task A_partition_scoped_scrub_leaves_the_other_partitions_alone()
    {
        using var harness = NewHarness();
        var (a, b) = await SeedAsync(harness);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Metadata, a.Id, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        ResultOf(job).Checked.Should().Be(5);
        (await BlobsOnAsync(harness, b.Id)).Should().OnlyContain(blob => blob.LastVerifiedAt == null);
    }

    [Fact]
    public async Task A_crashed_scrub_carries_on_after_its_last_checkpointed_blob()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);
        var blobs = (await BlobsOnAsync(harness, a.Id)).OrderBy(blob => blob.Id, StringComparer.Ordinal).ToList();

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Metadata, a.Id, null));

        // What a crash after the third blob left behind.
        enqueued.CheckpointJson = JsonSerializer.Serialize(new ScrubCheckpoint(blobs[2].Id, 3, 3, 0, 0, 0, 0, 0));
        await ((IJobRepository)harness.Index).UpdateAsync(enqueued, Ct);

        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        ResultOf(job).Checked.Should().Be(5, "the resumed pass reports the whole sweep, not just its own half");
        blobs.Take(3).Should().OnlyContain(blob => blob.LastVerifiedAt == null, "the first three were never re-read");
        (await BlobsOnAsync(harness, a.Id)).Where(blob => string.CompareOrdinal(blob.Id, blobs[2].Id) > 0)
            .Should().OnlyContain(blob => blob.LastVerifiedAt != null);
    }

    [Fact]
    public async Task A_cancel_between_blobs_stops_the_scrub()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Metadata, a.Id, null));
        enqueued.CancelRequested = true;
        await ((IJobRepository)harness.Index).UpdateAsync(enqueued, Ct);

        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Cancelled);
        CheckpointOf(job).Checked.Should().Be(1, "the cancel is noticed at the first blob boundary");
    }

    /// <summary>FS §7: <c>scrub</c> is not on the list of code paths allowed to delete a provider object, and
    /// a missing object is the exact case where a "tidy up" would be tempting.</summary>
    [Fact]
    public async Task A_missing_object_is_reported_and_nothing_at_the_provider_is_touched()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);
        var adapter = harness.AdapterFor(a);
        await adapter.DeleteAsync(new ProviderRef("vol/a2.bin"), Ct);
        adapter.Calls.Clear();

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Full, a.Id, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        var result = ResultOf(job);
        result.Missing.Should().Be(1);
        result.Ok.Should().Be(4);
        adapter.Calls.Should().OnlyContain(
            call => call.StartsWith("read ", StringComparison.Ordinal) || call.StartsWith("stat ", StringComparison.Ordinal));
        adapter.Objects.Should().HaveCount(4, "nothing was created or removed");
    }

    [Fact]
    public async Task A_full_scrub_catches_a_byte_flipped_behind_our_back()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);
        var adapter = harness.AdapterFor(a);

        var corrupt = (byte[])adapter.Objects["vol/a1.bin"].Clone();
        corrupt[10] ^= 0xFF;
        adapter.OverwriteObjectBytes(Psps.Core.Paths.ProviderPath.Parse("vol/a1.bin"), corrupt);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Full, a.Id, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        var result = ResultOf(job);
        result.HashMismatch.Should().Be(1);
        result.Ok.Should().Be(4);
    }

    [Fact]
    public async Task A_sampled_full_scrub_checks_a_subset_and_the_same_subset_every_time()
    {
        using var harness = NewHarness();
        var a = harness.AddPartition("A", provider: AProvider);

        // Enough blobs that "a 50% sample drew all of them, or none" is not a coin toss this test can lose:
        // the ids are fresh ULIDs on every run, so the sample really is different each time.
        const int Files = 40;
        for (var i = 0; i < Files; i++)
        {
            await TestSupport.UploadAsync(harness, $"/vol/s{i:D2}.bin", Payload(32, seed: 300 + i), partitionOverride: "A");
        }

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Full, a.Id, 50));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        var result = ResultOf(job);
        result.Checked.Should().BeInRange(1, Files - 1, "a 50% sample is neither nothing nor everything");
        result.Checked.Should().Be(Files - result.Skipped);

        var firstPass = (await BlobsOnAsync(harness, a.Id))
            .Where(blob => blob.LastVerifiedAt is not null)
            .Select(blob => blob.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToList();

        // The same job run again — a restart that re-queued it, say — must draw the same sample, or a
        // resumed sweep would verify a different set from the one it started on.
        foreach (var blob in await BlobsOnAsync(harness, a.Id))
        {
            blob.LastVerifiedAt = null;
            await ((IBlobRepository)harness.Index).UpdateAsync(blob, Ct);
        }

        job.Status = JobStatus.Queued;
        job.CheckpointJson = null;
        job.FinishedAt = null;
        await ((IJobRepository)harness.Index).UpdateAsync(job, Ct);
        var again = await harness.RunJobToCompletionAsync(job.Id, Ct);

        ResultOf(again).Checked.Should().Be(result.Checked);
        (await BlobsOnAsync(harness, a.Id))
            .Where(blob => blob.LastVerifiedAt is not null)
            .Select(blob => blob.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .Should().Equal(firstPass);
    }

    [Fact]
    public async Task A_sample_of_a_hundred_percent_checks_everything()
    {
        using var harness = NewHarness();
        var (a, _) = await SeedAsync(harness);

        var enqueued = await EnqueueAsync(harness, new ScrubParams(ScrubLevels.Full, a.Id, 100));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        ResultOf(job).Checked.Should().Be(5);
    }

    [Fact]
    public async Task A_level_nobody_implements_fails_the_job_rather_than_verifying_nothing()
    {
        using var harness = NewHarness();
        await SeedAsync(harness);

        var enqueued = await EnqueueAsync(harness, new ScrubParams("deep", null, null));
        var job = await harness.RunJobToCompletionAsync(enqueued.Id, Ct);

        job.Status.Should().Be(JobStatus.Failed);
        job.Error.Should().Contain("deep");
    }
}

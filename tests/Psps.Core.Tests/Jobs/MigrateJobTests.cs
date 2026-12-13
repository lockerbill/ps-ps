using System.Text.Json;
using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>migrate</c> job (FS §9, §16): one blob, reported as one item, whose report is what
/// <c>GET /v1/jobs/{id}</c> shows afterwards. A superseded blob FAILS it — a single migrate is a user's
/// request for one named file, so "somebody else moved it" is an answer, not something to swallow.</summary>
public sealed class MigrateJobTests
{
    private const string SourceProvider = "fake";
    private const string TargetProvider = "fake-target";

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

    [Fact]
    public async Task A_migrate_job_reports_one_item_and_the_bytes_it_moved()
    {
        using var harness = NewHarness();
        var source = harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        var content = Payload(5000, 1);
        var uploaded = await TestSupport.UploadAsync(harness, "/vol/a.bin", content, partitionOverride: "A");

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/a.bin"), "B", Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);

        var progress = JsonSerializer.Deserialize<JobProgress>(finished.ProgressJson!)!;
        progress.Done.Should().Be(1);
        progress.Total.Should().Be(1);
        progress.BytesDone.Should().Be(5000);
        progress.BytesTotal.Should().Be(5000);

        var result = JsonSerializer.Deserialize<JsonElement>(finished.ResultJson!);
        result.GetProperty("blobId").GetString().Should().Be(uploaded.Node.Blob!.Id);
        result.GetProperty("bytes").GetInt64().Should().Be(5000);
        result.GetProperty("from").GetString().Should().Be(source.Id);
        result.GetProperty("to").GetString().Should().Be(target.Id);

        harness.AdapterFor(target).Objects.Should().ContainKey("vol/a.bin");
        harness.AdapterFor(source).Objects.Should().NotContainKey("vol/a.bin");
    }

    [Fact]
    public async Task The_job_records_its_total_before_the_first_byte_moves()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/early.bin", Payload(3000, 2), partitionOverride: "A");

        // The put is where the first byte moves; the progress row must already be there by then.
        JobProgress? atFirstByte = null;
        harness.AdapterFor(target).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "put", StringComparison.Ordinal) && atFirstByte is null)
            {
                var row = ((IJobRepository)harness.Index).GetByIdAsync(harness.CurrentJob.Job!.Id, CancellationToken.None).GetAwaiter().GetResult();
                atFirstByte = JsonSerializer.Deserialize<JobProgress>(row!.ProgressJson!);
            }

            return null;
        };

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/early.bin"), "B", Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        atFirstByte.Should().NotBeNull();
        atFirstByte!.Done.Should().Be(0);
        atFirstByte.BytesDone.Should().Be(0);
        atFirstByte.BytesTotal.Should().Be(3000);
    }

    [Fact]
    public async Task A_blob_that_was_superseded_fails_the_job_and_names_it()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        var content = Payload(2048, 3);

        var uploaded = await TestSupport.UploadAsync(harness, "/vol/race.bin", content, partitionOverride: "A");
        var reference = (await TestSupport.UploadAsync(harness, "/vol/race2.bin", content, partitionOverride: "A")).Node.Node;
        var blobId = uploaded.Node.Blob!.Id;

        harness.AdapterFor(target).ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal))
            {
                harness.Index.Blobs[blobId].HolderNodeId = reference.Id;
            }

            return null;
        };

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/race.bin"), "B", Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Failed);
        finished.Error.Should().Contain(blobId);
        finished.ResultJson.Should().BeNull();
        harness.Index.Blobs[blobId].PartitionId.Should().Be(harness.Index.Partitions.Values.Single(p => p.Name == "A").Id);
        harness.AdapterFor(target).Objects.Should().BeEmpty();
    }

    /// <summary>A crash mid-copy leaves a half-written temporary the dead process could not clean up (here:
    /// a provider that refuses the cleanup delete, which is what a dead process looks like from the outside).
    /// The resumed run does not try to adopt it — it writes a temporary of its OWN and finishes; the orphan
    /// carries the reserved <c>.psps-upload-</c> name, which is what <c>upload-cleanup</c> sweeps by.</summary>
    [Fact]
    public async Task A_run_resumed_after_a_crash_writes_a_new_temporary_and_leaves_the_old_one_for_upload_cleanup()
    {
        using var harness = NewHarness();
        harness.Settings.Current.Upload.PartSize = 1024;
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        var content = Payload(4096, 4);
        await TestSupport.UploadAsync(harness, "/vol/crash.bin", content, partitionOverride: "A");

        var targetAdapter = harness.AdapterFor(target);
        using var host = new CancellationTokenSource();
        targetAdapter.ThrowOn = (op, _) => op switch
        {
            "complete-upload" => Cancel(host),
            "abort-upload" or "delete" => new StorageException("fake", "the process is gone"),
            _ => null,
        };

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/crash.bin"), "B", Ct);

        await harness.Dispatcher.RunOnceAsync(host.Token);
        await harness.Dispatcher.DrainAsync();

        var crashed = (await ((IJobRepository)harness.Index).GetByIdAsync(job.Id, Ct))!;
        crashed.Status.Should().Be(JobStatus.Running, "a job stopped by shutdown stays running for recovery");

        var orphans = targetAdapter.Objects.Keys.Where(k => k.Contains(".psps-upload-", StringComparison.Ordinal)).ToList();
        orphans.Should().ContainSingle();

        // The process came back.
        targetAdapter.ThrowOn = null;
        await harness.Dispatcher.RecoverAfterRestartAsync(Ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, Ct);

        finished.Status.Should().Be(JobStatus.Succeeded, finished.Error);
        targetAdapter.Objects["vol/crash.bin"].Should().Equal(content);
        targetAdapter.Objects.Keys
            .Where(k => k.Contains(".psps-upload-", StringComparison.Ordinal))
            .Should().Equal(orphans, "the second attempt used a temporary name of its own and moved it away");
    }

    private static Exception Cancel(CancellationTokenSource host)
    {
        host.Cancel();
        return new OperationCanceledException(host.Token);
    }
}

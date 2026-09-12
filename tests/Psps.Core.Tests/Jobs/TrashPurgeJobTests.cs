using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>trash-purge</c> handler (FS §7): everything past <c>trash.retention</c> goes, everything
/// younger stays, and the job reports what it did.</summary>
public sealed class TrashPurgeJobTests
{
    [Fact]
    public async Task Entries_past_the_retention_are_purged_and_younger_ones_are_kept()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);
        harness.Settings.Current.Trash.Retention = TimeSpan.FromHours(1);

        var old = await TrashAsync(harness, "/vol/old.bin", "old"u8.ToArray());
        harness.Clock.Advance(TimeSpan.FromHours(2));
        var recent = await TrashAsync(harness, "/vol/recent.bin", "recent"u8.ToArray());

        var job = await RunAsync(harness, ct);

        harness.Index.Nodes.Should().NotContainKey(old);
        harness.Index.Nodes[recent].State.Should().Be(NodeState.Trashed);
        harness.Index.Partitions[partition.Id].UsedBytes.Should().Be("recent"u8.ToArray().Length);
        Progress(job).Done.Should().Be(1);
        Progress(job).Total.Should().Be(1);
    }

    [Fact]
    public async Task Nothing_expired_is_a_successful_no_op()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        await TrashAsync(harness, "/vol/fresh.bin", "fresh"u8.ToArray());

        var job = await RunAsync(harness, ct);

        harness.Index.Nodes.Values.Should().Contain(n => n.State == NodeState.Trashed);
        Progress(job).Done.Should().Be(0);
    }

    [Fact]
    public async Task The_handler_answers_to_the_trash_purge_kind()
    {
        using var harness = NewHarness(out _);
        NewJob(harness).Kind.Should().Be(JobKinds.TrashPurge);
    }

    private static ServiceTestHarness NewHarness(out Partition partition)
    {
        var harness = new ServiceTestHarness();
        partition = harness.AddPartition("p1");
        return harness;
    }

    private static TrashPurgeJob NewJob(ServiceTestHarness harness) =>
        new(harness.Trash, NullLogger<TrashPurgeJob>.Instance);

    private static async Task<string> TrashAsync(ServiceTestHarness harness, string path, byte[] content)
    {
        var ct = TestContext.Current.CancellationToken;
        var uploaded = await TestSupport.UploadAsync(harness, path, content);
        await harness.Namespace.DeleteAsync(VirtualPath.Parse(path), recursive: false, permanent: false, ct);
        return uploaded.Node.Node.Id;
    }

    private static async Task<Job> RunAsync(ServiceTestHarness harness, CancellationToken ct)
    {
        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = JobKinds.TrashPurge,
            Status = JobStatus.Running,
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = harness.Clock.UtcNow,
        };

        await ((IJobRepository)harness.Index).AddAsync(job, ct);
        await NewJob(harness).RunAsync(new JobContext(job, harness.Index, harness.Clock), ct);
        return job;
    }

    private static JobProgress Progress(Job job) =>
        JsonSerializer.Deserialize<JobProgress>(job.ProgressJson!)!;
}

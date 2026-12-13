using System.Text.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>What <c>POST /v1/files/migrate</c> and <c>psps migrate</c> go through (FS §9, §13): everything
/// that can be decided before a byte moves is decided here, so the caller gets a 400/404/409 rather than a job
/// that fails a second later.</summary>
public sealed class MigrationServiceTests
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

    [Fact]
    public async Task Enqueuing_names_both_partitions_locks_the_holders_path_and_carries_the_blob()
    {
        using var harness = NewHarness();
        var source = harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        var outcome = await TestSupport.UploadAsync(harness, "/vol/a.bin", new byte[2048], partitionOverride: "A");

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/a.bin"), "B", Ct);

        job.Kind.Should().Be(JobKinds.Migrate);
        job.Status.Should().Be(JobStatus.Queued);
        JobService.PartitionIdsOf(job).Should().BeEquivalentTo([source.Id, target.Id]);
        JobService.LockedPrefixesOf(job).Select(p => p.Value).Should().Equal(["/vol/a.bin"]);

        var parameters = JsonSerializer.Deserialize<JsonElement>(job.ParamsJson);
        parameters.GetProperty("blobId").GetString().Should().Be(outcome.Node.Blob!.Id);
        parameters.GetProperty("path").GetString().Should().Be("/vol/a.bin");
        parameters.GetProperty("toPartitionId").GetString().Should().Be(target.Id);
        parameters.GetProperty("bytes").GetInt64().Should().Be(2048);
    }

    [Fact]
    public async Task The_target_may_be_named_by_id_as_well_as_by_name()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/byid.bin", new byte[16], partitionOverride: "A");

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/byid.bin"), target.Id, Ct);

        JsonSerializer.Deserialize<JsonElement>(job.ParamsJson).GetProperty("toPartitionId").GetString().Should().Be(target.Id);
    }

    [Fact]
    public async Task A_folder_is_refused()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/dir/a.bin", new byte[16], partitionOverride: "A");

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/dir"), "B", Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("folder");
    }

    [Fact]
    public async Task An_unknown_path_is_not_found()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/nope.bin"), "B", Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task An_unknown_partition_is_not_found()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        await TestSupport.UploadAsync(harness, "/vol/known.bin", new byte[16], partitionOverride: "A");

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/known.bin"), "nowhere", Ct);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task Migrating_to_the_partition_the_file_is_already_on_is_refused()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/same.bin", new byte[16], partitionOverride: "A");

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/same.bin"), "A", Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("already on");
    }

    [Theory]
    [InlineData(PartitionState.ReadOnly)]
    [InlineData(PartitionState.Draining)]
    public async Task A_target_that_is_not_a_legal_destination_is_refused(PartitionState state)
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        target.State = state;
        await TestSupport.UploadAsync(harness, "/vol/ro.bin", new byte[16], partitionOverride: "A");

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/ro.bin"), "B", Ct);

        (await act.Should().ThrowAsync<ValidationException>()).Which.Message.Should().Contain("active");
    }

    /// <summary>A target that is switched off or unreachable is a 503 the caller may retry, not a 400 — the
    /// same split the migrator itself makes, so the pre-flight and the job agree.</summary>
    [Theory]
    [InlineData(PartitionState.Disabled)]
    [InlineData(PartitionState.Unreachable)]
    public async Task A_target_that_cannot_be_used_is_unavailable_rather_than_invalid(PartitionState state)
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        var target = harness.AddPartition("B", provider: TargetProvider);
        target.State = state;
        await TestSupport.UploadAsync(harness, "/vol/down.bin", new byte[16], partitionOverride: "A");

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/down.bin"), "B", Ct);

        (await act.Should().ThrowAsync<PartitionUnavailableException>()).Which.PartitionName.Should().Be("B");
    }

    [Fact]
    public async Task A_path_a_folder_job_has_locked_is_refused()
    {
        using var harness = NewHarness();
        var source = harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);
        await TestSupport.UploadAsync(harness, "/vol/locked.bin", new byte[16], partitionOverride: "A");

        await harness.Jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.FolderMove, new { }, [source.Id], [VirtualPath.Parse("/vol")]), Ct);

        var act = () => harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/locked.bin"), "B", Ct);

        await act.Should().ThrowAsync<JobConflictException>();
    }

    /// <summary>A migration writes at the HOLDER's location, not at the path the caller named (DS §3.3): a
    /// dedup reference names content that physically lives somewhere else, and locking the reference's own
    /// path would guard nothing.</summary>
    [Fact]
    public async Task Migrating_a_reference_locks_the_holders_path_rather_than_the_one_that_was_named()
    {
        using var harness = NewHarness();
        harness.AddPartition("A", provider: SourceProvider);
        harness.AddPartition("B", provider: TargetProvider);
        var content = new byte[64];
        Random.Shared.NextBytes(content);

        await TestSupport.UploadAsync(harness, "/vol/holder.bin", content, partitionOverride: "A");
        await TestSupport.UploadAsync(harness, "/vol/reference.bin", content, partitionOverride: "A");

        var job = await harness.Migrations.EnqueueMigrateAsync(VirtualPath.Parse("/vol/reference.bin"), "B", Ct);

        JobService.LockedPrefixesOf(job).Select(p => p.Value).Should().Equal(["/vol/holder.bin"]);
        JsonSerializer.Deserialize<JsonElement>(job.ParamsJson).GetProperty("path").GetString().Should().Be("/vol/reference.bin");
    }
}

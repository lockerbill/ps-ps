using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

// A local name for the domain record: the sibling Psps.Core.Upload namespace (ChunkAligner,
// KeyedAsyncLock) is a member of the enclosing Psps.Core namespace, so an unqualified "Upload"
// here would resolve to THAT namespace, not this type — enclosing-scope namespace members are
// checked before using directives. The alias changes nothing about the type itself (still
// Psps.Core.Domain.Upload everywhere else); it just gives this file a name that does not collide.
using UploadRow = Psps.Core.Domain.Upload;

namespace Psps.Core.Tests.Jobs;

/// <summary>The <c>upload-cleanup</c> handler: what the M3 <c>UploadCleanupService</c> stand-in did (expired
/// sessions, orphaned part-buffer directories) plus the sweep for <c>.psps-upload-*</c> temporaries that no
/// session owns any more (FS §7's "discarding an upload temporary" bullet).</summary>
public sealed class UploadCleanupJobTests
{
    [Fact]
    public async Task Expired_sessions_are_aborted_and_live_ones_are_left_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);

        _ = await BeginAsync(harness, "/vol/stale.bin");
        harness.Clock.Advance(harness.Settings.Current.Upload.SessionTtl + TimeSpan.FromMinutes(1));
        var fresh = await BeginAsync(harness, "/vol/fresh.bin");

        var job = await RunAsync(harness, ct);

        harness.Index.Uploads.Keys.Should().Equal(fresh);
        harness.Index.Partitions[partition.Id].ReservedBytes.Should().Be(4);
        Progress(job).Done.Should().Be(1, "one expired session was cleaned up");
    }

    [Fact]
    public async Task Orphaned_part_buffer_directories_are_removed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out _);
        var buffer = harness.PartBuffer;

        Directory.CreateDirectory(Path.Combine(buffer.Root, "u_dead"));
        await File.WriteAllBytesAsync(Path.Combine(buffer.Root, "u_dead", "1"), [1, 2, 3], ct);

        await RunAsync(harness, ct);

        Directory.Exists(Path.Combine(buffer.Root, "u_dead")).Should().BeFalse();
    }

    [Fact]
    public async Task An_unreferenced_temporary_past_the_session_ttl_is_deleted_and_nothing_else_is()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var partition);
        var adapter = harness.AdapterFor(partition);
        var ttl = harness.Settings.Current.Upload.SessionTtl;

        await SeedObjectAsync(adapter, "vol/.psps-upload-01-orphan.bin", harness.Clock.UtcNow - ttl - TimeSpan.FromHours(1), ct);
        await SeedObjectAsync(adapter, "vol/.psps-upload-02-owned.bin", harness.Clock.UtcNow - ttl - TimeSpan.FromHours(1), ct);
        await SeedObjectAsync(adapter, "vol/.psps-upload-03-young.bin", harness.Clock.UtcNow - TimeSpan.FromMinutes(5), ct);
        await SeedObjectAsync(adapter, "vol/keep-me.bin", harness.Clock.UtcNow - ttl - TimeSpan.FromDays(7), ct);

        await SeedUploadRowAsync(harness, partition, "vol/.psps-upload-02-owned.bin", ct);
        adapter.Calls.Clear();

        await RunAsync(harness, ct);

        adapter.Objects.Keys.Should().BeEquivalentTo(
        [
            "vol/.psps-upload-02-owned.bin",
            "vol/.psps-upload-03-young.bin",
            "vol/keep-me.bin",
        ]);
        adapter.Calls.Should().Contain("delete vol/.psps-upload-01-orphan.bin");
        adapter.Calls.Should().NotContain(c => c.StartsWith("delete vol/keep-me", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_sweep_covers_every_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake2"));
        var first = harness.AddPartition("p1");
        var second = harness.AddPartition("p2", provider: "fake2");
        var ttl = harness.Settings.Current.Upload.SessionTtl;
        var stale = harness.Clock.UtcNow - ttl - TimeSpan.FromHours(1);

        await SeedObjectAsync(harness.AdapterFor(first), "vol/.psps-upload-a-x.bin", stale, ct);
        await SeedObjectAsync(harness.AdapterFor(second), "vol/.psps-upload-b-y.bin", stale, ct);

        await RunAsync(harness, ct);

        harness.AdapterFor(first).Objects.Should().BeEmpty();
        harness.AdapterFor(second).Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task A_partition_whose_provider_is_unreachable_does_not_stop_the_others()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = new ServiceTestHarness(new FakeAdapterFactory(), new FakeAdapterFactory("fake2"));
        var broken = harness.AddPartition("p1");
        var healthy = harness.AddPartition("p2", provider: "fake2");
        var stale = harness.Clock.UtcNow - harness.Settings.Current.Upload.SessionTtl - TimeSpan.FromHours(1);

        await SeedObjectAsync(harness.AdapterFor(broken), "vol/.psps-upload-a-x.bin", stale, ct);
        await SeedObjectAsync(harness.AdapterFor(healthy), "vol/.psps-upload-b-y.bin", stale, ct);
        harness.AdapterFor(broken).ThrowOn = (op, _) =>
            op == "list" ? new StorageException("fake", "provider is down") : null;

        await RunAsync(harness, ct);

        harness.AdapterFor(broken).Objects.Should().ContainKey("vol/.psps-upload-a-x.bin");
        harness.AdapterFor(healthy).Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task The_handler_answers_to_the_upload_cleanup_kind()
    {
        using var harness = NewHarness(out _);
        NewJob(harness).Kind.Should().Be(JobKinds.UploadCleanup);
    }

    private static ServiceTestHarness NewHarness(out Partition partition)
    {
        var harness = new ServiceTestHarness();
        partition = harness.AddPartition("p1");
        return harness;
    }

    private static UploadCleanupJob NewJob(ServiceTestHarness harness) =>
        new(
            harness.Sessions,
            harness.PartBuffer,
            harness.Index,
            harness.Index,
            harness.Registry,
            harness.Settings,
            NullLogger<UploadCleanupJob>.Instance);

    private static async Task<string> BeginAsync(ServiceTestHarness harness, string path)
    {
        var begun = await harness.Sessions.BeginAsync(
            new BeginUploadRequest(VirtualPath.Parse(path), 4, null, null, null, null, Overwrite: true, "k_test", "rest"),
            TestContext.Current.CancellationToken);

        return begun.UploadId;
    }

    private static async Task SeedObjectAsync(InMemoryAdapter adapter, string path, DateTimeOffset modified, CancellationToken ct) =>
        await adapter.PutAsync(
            ProviderPath.Parse(path),
            new MemoryStream("bytes"u8.ToArray()),
            5,
            new PutOptions(Mtime: modified),
            ct);

    /// <summary>An <c>uploads</c> row whose temporary is <paramref name="tempPath"/> and which is nowhere near
    /// expiry — the reason the sweep must leave that object alone.</summary>
    private static async Task SeedUploadRowAsync(ServiceTestHarness harness, Partition partition, string tempPath, CancellationToken ct) =>
        await ((IUploadRepository)harness.Index).AddAsync(
            new UploadRow
            {
                Id = Id.New(Id.Upload),
                Kind = "rest",
                Path = "/vol/owned.bin",
                PartitionId = partition.Id,
                PartSize = 4,
                HashState = [],
                ProviderSessionJson = "{}",
                ApiKeyId = "k_test",
                TempPath = tempPath,
                CreatedAt = harness.Clock.UtcNow,
                LastActivityAt = harness.Clock.UtcNow,
                ExpiresAt = harness.Clock.UtcNow.AddDays(30),
            },
            ct);

    private static async Task<Job> RunAsync(ServiceTestHarness harness, CancellationToken ct)
    {
        var job = new Job
        {
            Id = Id.New(Id.Job),
            Kind = JobKinds.UploadCleanup,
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

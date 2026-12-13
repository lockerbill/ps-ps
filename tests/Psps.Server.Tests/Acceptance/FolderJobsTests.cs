using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>M6 Task 5 acceptance (task-5-brief.md step 5; FS §3.3, DS §8.2): a folder move, copy or recursive
/// delete over a subtree that holds files is answered <c>202</c> with a job, the locked prefixes refuse writes
/// while it is outstanding, and — the big one, <c>[Trait("Category", "Perf")]</c> — a five-thousand-file
/// delete survives the server being restarted underneath it and finishes exactly once.</summary>
public sealed class FolderJobsTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_recursive_delete_of_a_subtree_with_files_is_202_and_the_job_trashes_them()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await SeedAsync(client, "/vol/big", ["a.txt", "sub/b.txt", "sub/c.txt"], ct);

        using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/big", recursive: true), ct);

        var jobId = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.FolderDelete, ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, jobId, ct);
        job.GetProperty("status").GetString().Should().Be("succeeded");
        job.GetProperty("progress").GetProperty("done").GetInt64().Should().Be(3);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/big"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await TrashedPathsAsync(client, "/vol/big", ct)).Should()
            .BeEquivalentTo(["/vol/big/a.txt", "/vol/big/sub/b.txt", "/vol/big/sub/c.txt"]);
        Directory.Exists(Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "big")).Should().BeFalse();
    }

    [Fact]
    public async Task A_recursive_delete_of_a_subtree_with_no_files_is_still_204()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using var mkdir = await client.PostAsJsonAsync("/v1/folders", new { path = "/vol/hollow/deeper" }, ct);
        mkdir.EnsureSuccessStatusCode();

        using var response = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/hollow", recursive: true), ct);

        response.StatusCode.Should().Be(HttpStatusCode.NoContent);
        using var jobs = await client.GetAsync("/v1/jobs", ct);
        (await jobs.JsonAsync(ct)).GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Moving_a_folder_is_202_and_the_job_moves_the_objects()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await SeedAsync(client, "/vol/mv-src", ["a.txt", "sub/b.txt"], ct);

        using var response = await client.PostAsJsonAsync("/v1/files/move", new { from = "/vol/mv-src", to = "/vol/mv-dst" }, ct);
        var jobId = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.FolderMove, ct);

        // DS §8.2: the index rewrite already committed with the job row, so the new tree reads correctly
        // while the objects are still catching up.
        using var earlyStat = await client.GetAsync(HttpExtensions.StatUri("/vol/mv-dst/sub/b.txt"), ct);
        earlyStat.StatusCode.Should().Be(HttpStatusCode.OK);

        (await JobsHttp.WaitForTerminalAsync(client, jobId, ct)).GetProperty("status").GetString().Should().Be("succeeded");

        (await client.GetBytesAsync("/vol/mv-dst/a.txt", ct)).Should().Equal(Payload("/vol/mv-src/a.txt"));
        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol");
        File.Exists(Path.Combine(providerRoot, "mv-dst", "sub", "b.txt")).Should().BeTrue();
        Directory.Exists(Path.Combine(providerRoot, "mv-src")).Should().BeFalse();
    }

    [Fact]
    public async Task Copying_a_folder_is_202_and_both_trees_read_back()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await SeedAsync(client, "/vol/cp-src", ["a.txt", "sub/b.txt"], ct);

        using var response = await client.PostAsJsonAsync("/v1/files/copy", new { from = "/vol/cp-src", to = "/vol/cp-dst" }, ct);
        await JobsHttp.AwaitSuccessAsync(client, response, JobKinds.FolderCopy, ct);

        (await client.GetBytesAsync("/vol/cp-src/sub/b.txt", ct)).Should().Equal(Payload("/vol/cp-src/sub/b.txt"));
        (await client.GetBytesAsync("/vol/cp-dst/sub/b.txt", ct)).Should().Equal(Payload("/vol/cp-src/sub/b.txt"));
    }

    /// <summary>FS §3.3: while a folder job is outstanding its locked prefixes refuse writes with a 409
    /// <c>JobConflict</c>. The job is held in the queue by occupying the one dispatcher slot with a test job
    /// that waits on a gate, so the window is the test's to control rather than a race against a delete that
    /// takes milliseconds.</summary>
    [Fact]
    public async Task A_write_under_a_locked_prefix_is_refused_while_the_job_is_outstanding()
    {
        var gate = new TaskCompletionSource();
        var handler = new TestJobHandler(TestJobHandler.TestKind) { Body = async (_, _) => await gate.Task };
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Jobs:MaxConcurrent"] = "1";
            o.ConfigureServices = services => services.AddSingleton<IJobHandler>(handler);
        });

        var ct = TestContext.Current.CancellationToken;
        using var client = factory.CreateClient();
        await SeedAsync(client, "/vol/locked", ["a.txt"], ct);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<JobService>().EnqueueAsync(
                new EnqueueJob(TestJobHandler.TestKind, new { }, [], []), ct);
        }

        using var accepted = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/locked", recursive: true), ct);
        var jobId = await JobsHttp.AcceptedJobIdAsync(accepted, JobKinds.FolderDelete, ct);

        using var blocked = await client.PutContentAsync("/vol/locked/new.bin", [1, 2, 3], ct: ct);
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(blocked, ct)).Code.Should().Be("JobConflict");

        using var elsewhere = await client.PutContentAsync("/vol/unlocked.bin", [1, 2, 3], ct: ct);
        elsewhere.IsSuccessStatusCode.Should().BeTrue("a lock on one subtree does not shut the volume");

        gate.SetResult();
        (await JobsHttp.WaitForTerminalAsync(client, jobId, ct)).GetProperty("status").GetString().Should().Be("succeeded");

        using var afterwards = await client.PutContentAsync("/vol/locked/new.bin", [1, 2, 3], ct: ct);
        afterwards.IsSuccessStatusCode.Should().BeTrue("a finished job holds no locks");
    }

    /// <summary>The acceptance scenario of task-5-brief.md step 5: five thousand files, a recursive delete, a
    /// server restart partway through it, and exactly five thousand trash entries at the end — nothing
    /// trashed twice, nothing missed.
    ///
    /// <para>The tree is seeded straight through <c>UploadService</c> on the server's own container rather
    /// than over HTTP: five thousand round trips through TestServer is minutes of the test spent proving
    /// nothing this test is about.</para></summary>
    [Fact]
    [Trait("Category", "Perf")]
    public async Task Five_thousand_files_deleted_through_a_restart_finish_exactly_once()
    {
        const int FileCount = 5000;
        const string Root = "/vol/huge";
        var ct = TestContext.Current.CancellationToken;

        await SeedManyAsync(Root, FileCount, ct);

        string jobId;
        using (var client = _factory.CreateClient())
        {
            using var response = await client.DeleteAsync(HttpExtensions.DeleteUri(Root, recursive: true), ct);
            jobId = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.FolderDelete, ct);

            var running = await WaitForProgressAsync(client, jobId, 1000, ct);
            running.GetProperty("status").GetString().Should().Be("running");
        }

        await _factory.RestartAsync();

        using var resumed = _factory.CreateClient();
        var job = await JobsHttp.WaitForTerminalAsync(resumed, jobId, ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the job's error was: {0}", job.GetProperty("error"));
        job.GetProperty("progress").GetProperty("done").GetInt64().Should().Be(FileCount);

        (await TrashedPathsAsync(resumed, Root, ct)).Should().HaveCount(FileCount).And.OnlyHaveUniqueItems();

        using var stat = await resumed.GetAsync(HttpExtensions.StatUri(Root), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        Directory.Exists(Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "huge")).Should().BeFalse();
    }

    // ---- helpers ----

    /// <summary>Content unique per path, so no two seeded files share a blob (FS §8.1 dedup) and the provider
    /// really does hold one object per node.</summary>
    private static byte[] Payload(string path) => Encoding.UTF8.GetBytes($"content of {path}");

    private static async Task SeedAsync(HttpClient client, string root, string[] relativePaths, CancellationToken ct)
    {
        foreach (var relative in relativePaths)
        {
            var path = $"{root}/{relative}";
            using var response = await client.PutContentAsync(path, Payload(path), ct: ct);
            response.EnsureSuccessStatusCode();
        }
    }

    private async Task SeedManyAsync(string root, int count, CancellationToken ct)
    {
        for (var i = 0; i < count; i++)
        {
            var name = i.ToString("D4", CultureInfo.InvariantCulture);
            var path = $"{root}/d{i % 10}/f{name}.bin";
            var payload = Payload(path);

            await using var scope = _factory.Services.CreateAsyncScope();
            using var content = new MemoryStream(payload);
            await scope.ServiceProvider.GetRequiredService<UploadService>().PutAsync(
                new PutRequest(VirtualPath.Parse(path), content, payload.Length, null, null, null, null, FailIfExists: false),
                ct);
        }
    }

    private static async Task<JsonElement> WaitForProgressAsync(HttpClient client, string id, long done, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            var job = await JobsHttp.GetAsync(client, id, ct);
            var progress = job.GetProperty("progress");
            if (progress.ValueKind != JsonValueKind.Null && progress.GetProperty("done").GetInt64() >= done)
            {
                return job;
            }

            if (job.GetProperty("status").GetString() is "succeeded" or "failed" or "cancelled")
            {
                throw new InvalidOperationException($"Job '{id}' finished ({job.GetProperty("status")}) before reaching {done} files.");
            }

            await Task.Delay(10, ct);
        }

        throw new TimeoutException($"Job '{id}' never reached {done} files.");
    }

    private static async Task<List<string>> TrashedPathsAsync(HttpClient client, string pathPrefix, CancellationToken ct)
    {
        var paths = new List<string>();
        string? cursor = null;
        do
        {
            var uri = $"/v1/trash?limit=1000&pathPrefix={Uri.EscapeDataString(pathPrefix)}";
            if (cursor is not null)
            {
                uri += $"&cursor={Uri.EscapeDataString(cursor)}";
            }

            using var response = await client.GetAsync(uri, ct);
            response.EnsureSuccessStatusCode();
            var json = await response.JsonAsync(ct);
            paths.AddRange(json.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("originalPath").GetString()!));
            cursor = json.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        return paths;
    }
}

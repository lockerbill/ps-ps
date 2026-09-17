using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>The rescan over a real server and real files on disk (FS §4.2, §4.4, §11): the operation that
/// makes "files are stored as-is, mirroring the tree" (ADR-0009) worth something — whatever the index has
/// forgotten can be read back off the provider.
///
/// <para>Every one of these tests works by going BEHIND the server's back: files appear on disk, or vanish
/// from it, without a single request. That is the situation a rescan exists for, and the only way to write
/// it honestly.</para></summary>
public sealed class RescanTests : IAsyncLifetime
{
    private const string Slow = "slow-1";

    private PspsFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options => options.RegisterFaultyLocalFs = true);

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Slow);
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Files_dropped_straight_onto_the_provider_are_imported_and_readable()
    {
        using var client = _factory.CreateClient();

        var one = TestData.RandomBytes(1024, seed: 7001);
        var two = TestData.RandomBytes(2048, seed: 7002);
        var three = TestData.RandomBytes(512, seed: 7003);
        Drop("local-1", "vol/one.bin", one);
        Drop("local-1", "vol/two.bin", two);
        Drop("local-1", "vol/nested/three.bin", three);

        var report = await RescanAsync(client, "local-1");

        report.GetProperty("imported").GetInt64().Should().Be(3);
        report.GetProperty("conflicts").GetInt64().Should().Be(0);
        report.GetProperty("skipped").GetInt64().Should().Be(0);

        using var listed = await client.GetAsync(HttpExtensions.ListUri("/vol", recursive: true), Ct);
        listed.StatusCode.Should().Be(HttpStatusCode.OK);
        var names = (await listed.JsonAsync(Ct)).GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("path").GetString())
            .ToList();
        names.Should().Contain(["/vol/one.bin", "/vol/two.bin", "/vol/nested/three.bin", "/vol/nested"]);

        // The bytes come back byte-identical, and the SHA-256 the index now records is the file's own.
        (await client.GetBytesAsync("/vol/nested/three.bin", Ct)).Should().Equal(three);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/one.bin"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stat.JsonAsync(Ct)).GetProperty("sha256").GetString().Should().Be(Sha256Hex(one));
    }

    [Fact]
    public async Task A_file_deleted_from_the_provider_is_reported_missing_and_still_listed()
    {
        using var client = _factory.CreateClient();
        using (var put = await client.PutContentAsync("/vol/gone.bin", TestData.RandomBytes(1024, seed: 7010), ct: Ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        File.Delete(Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "gone.bin"));

        var report = await RescanAsync(client, "local-1");

        report.GetProperty("missing").GetInt64().Should().Be(1);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/gone.bin"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK, "a rescan never deletes an index entry");
        (await stat.JsonAsync(Ct)).GetProperty("integrity").GetString().Should().Be("missing");
    }

    [Fact]
    public async Task Adopting_missing_as_deleted_takes_the_file_out_of_the_listing()
    {
        using var client = _factory.CreateClient();
        using (var put = await client.PutContentAsync("/vol/gone.bin", TestData.RandomBytes(1024, seed: 7011), ct: Ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        File.Delete(Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "gone.bin"));

        var report = await RescanAsync(client, "local-1", adoptMissingAsDeleted: true);

        report.GetProperty("missing").GetInt64().Should().Be(1);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/gone.bin"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var listed = await client.GetAsync(HttpExtensions.ListUri("/vol"), Ct);
        (await listed.JsonAsync(Ct)).GetProperty("items").EnumerateArray().Should().BeEmpty();
    }

    [Fact]
    public async Task An_object_at_a_path_another_partition_already_owns_is_trashed_as_an_import_conflict()
    {
        await _factory.AddLocalFsPartitionAsync("local-2");
        using var client = _factory.CreateClient();

        var owned = TestData.RandomBytes(1024, seed: 7020);
        using (var put = await client.PutContentAsync("/vol/dup.bin", owned, ct: Ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // Whichever partition placement chose, the conflict is staged on the OTHER one.
        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/dup.bin"), Ct);
        var owner = (await stat.JsonAsync(Ct)).GetProperty("partition").GetProperty("name").GetString()!;
        var other = owner == "local-1" ? "local-2" : "local-1";

        var intruder = TestData.RandomBytes(2048, seed: 7021);
        Drop(other, "vol/dup.bin", intruder);

        var report = await RescanAsync(client, other);

        report.GetProperty("conflicts").GetInt64().Should().Be(1);
        report.GetProperty("imported").GetInt64().Should().Be(0);

        // The file the user had is untouched.
        (await client.GetBytesAsync("/vol/dup.bin", Ct)).Should().Equal(owned);

        using var trash = await client.GetAsync("/v1/trash", Ct);
        var entry = (await trash.JsonAsync(Ct)).GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("originalPath").GetString() == "/vol/dup.bin");
        entry.GetProperty("reason").GetString().Should().Be("import-conflict");

        // And it is restorable somewhere else, which is what FS §4.4 tells the user to do with it.
        using var restore = await client.PostAsJsonAsync(
            $"/v1/trash/{entry.GetProperty("id").GetString()}/restore", new { toPath = "/vol/rescued.bin" }, PspsJsonOptions.Web, Ct);
        restore.IsSuccessStatusCode.Should().BeTrue(await restore.Content.ReadAsStringAsync(Ct));
        (await client.GetBytesAsync("/vol/rescued.bin", Ct)).Should().Equal(intruder);
    }

    [Fact]
    public async Task A_stale_upload_temporary_is_reported_and_swept_by_the_cleanup_job()
    {
        using var client = _factory.CreateClient();

        var temporary = $"vol/.psps-upload-{Ulid.NewString()}-abandoned";
        Drop("local-1", temporary, TestData.RandomBytes(64, seed: 7030));
        var onDisk = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", temporary.Replace('/', Path.DirectorySeparatorChar));
        File.SetLastWriteTimeUtc(onDisk, DateTime.UtcNow - TimeSpan.FromDays(3));

        var report = await RescanAsync(client, "local-1");

        report.GetProperty("staleTemporaries").GetInt64().Should().Be(1);
        report.GetProperty("imported").GetInt64().Should().Be(0);

        // The rescan reports; the upload-cleanup job is the one FS §7 lets delete it.
        var cleanup = await WaitForJobAsync(client, JobKinds.UploadCleanup);
        await JobsHttp.WaitForTerminalAsync(client, cleanup, Ct);
        File.Exists(onDisk).Should().BeFalse();
    }

    [Fact]
    public async Task A_rescan_is_refused_while_a_folder_job_is_rewriting_the_partition()
    {
        await _factory.AddPartitionAsync(Slow, "localfs-faulty");
        using var client = _factory.CreateClient();

        // Everything has to land on the slow partition for the folder job to declare it.
        using (var disable = await client.PatchAsJsonAsync("/v1/partitions/local-1", new { state = "disabled" }, PspsJsonOptions.Web, Ct))
        {
            disable.IsSuccessStatusCode.Should().BeTrue();
        }

        for (var i = 0; i < 3; i++)
        {
            using var put = await client.PutContentAsync($"/work/f{i}.bin", TestData.RandomBytes(1024, seed: 7040 + i), ct: Ct);
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // Slow enough that the move is still holding its locks when the rescan asks.
        FaultyAdapterControl.For(Slow).Latency = TimeSpan.FromSeconds(1);

        using var move = await client.PostAsJsonAsync(
            "/v1/files/move", new { from = "/work", to = "/moved" }, PspsJsonOptions.Web, Ct);
        var moveJob = await JobsHttp.AcceptedJobIdAsync(move, JobKinds.FolderMove, Ct);

        using var rescan = await client.PostAsJsonAsync(
            $"/v1/partitions/{Slow}/rescan", new { adoptMissingAsDeleted = false }, PspsJsonOptions.Web, Ct);

        rescan.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await rescan.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("JobConflict");

        FaultyAdapterControl.For(Slow).Latency = TimeSpan.Zero;
        await JobsHttp.WaitForTerminalAsync(client, moveJob, Ct);
    }

    [Fact]
    public async Task Adding_a_partition_over_a_directory_that_already_holds_files_imports_them()
    {
        var directory = Path.Combine(Path.GetTempPath(), "psps-tests", "preloaded-" + Ulid.NewString());
        var payload = TestData.RandomBytes(1024, seed: 7050);
        Directory.CreateDirectory(Path.Combine(directory, "ps-ps", "vol"));
        await File.WriteAllBytesAsync(Path.Combine(directory, "ps-ps", "vol", "preloaded.bin"), payload, Ct);

        try
        {
            using var client = _factory.CreateClient();
            using var created = await client.PostAsJsonAsync(
                "/v1/partitions",
                new { name = "preloaded-1", provider = "localfs", config = new Dictionary<string, object?> { ["path"] = directory } },
                PspsJsonOptions.Web,
                Ct);

            created.StatusCode.Should().Be(HttpStatusCode.Created);

            var job = await WaitForJobAsync(client, JobKinds.Rescan);
            var terminal = await JobsHttp.WaitForTerminalAsync(client, job, Ct);
            terminal.GetProperty("status").GetString().Should().Be("succeeded");
            terminal.GetProperty("result").GetProperty("imported").GetInt64().Should().Be(1);

            (await client.GetBytesAsync("/vol/preloaded.bin", Ct)).Should().Equal(payload);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>One rescan, start to finish, returning the job's <c>result</c>.</summary>
    private static async Task<JsonElement> RescanAsync(HttpClient client, string partition, bool adoptMissingAsDeleted = false)
    {
        using var response = await client.PostAsJsonAsync(
            $"/v1/partitions/{partition}/rescan", new { adoptMissingAsDeleted }, PspsJsonOptions.Web, Ct);

        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.Rescan, Ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the job's error was: {0}", job.GetProperty("error"));
        return job.GetProperty("result");
    }

    /// <summary>Waits for a job of <paramref name="kind"/> to appear at all — a job something else started.</summary>
    private static async Task<string> WaitForJobAsync(HttpClient client, string kind)
    {
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            using var response = await client.GetAsync($"/v1/jobs?kind={kind}&limit=10", Ct);
            response.EnsureSuccessStatusCode();
            var items = (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray().ToList();
            if (items.Count > 0)
            {
                return items[0].GetProperty("id").GetString()!;
            }

            await Task.Delay(25, Ct);
        }

        throw new TimeoutException($"No '{kind}' job appeared.");
    }

    /// <summary>Writes a file straight into a partition's mirrored tree, which is exactly what a rescan is
    /// for: the server never sees it happen.</summary>
    private void Drop(string partition, string relativePath, byte[] content)
    {
        var file = Path.Combine(
            _factory.PartitionDir(partition), "ps-ps", relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllBytes(file, content);
    }

    private static string Sha256Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));
}

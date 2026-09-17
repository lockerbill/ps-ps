using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 8 end to end — "lose the server; restore the index from a snapshot on a provider
/// and carry on".
///
/// <para>The run is the real disaster: a server with files, folders, rules, two API keys, a trashed file and
/// a deduplicated pair takes a snapshot, then its DATA DIRECTORY IS DELETED — index, and everything only the
/// index knew. All that is kept is the master key, because a snapshot's provider secrets are encrypted under
/// it and FS §11 says so in as many words. The CLI then fetches the snapshot straight off a provider with no
/// server in the loop, and a new server starts on it.</para>
///
/// <para>What is asserted is that the namespace came back IDENTICAL, because that is the half no rescan can
/// rebuild: a provider knows where its bytes are, not which folder they belong to, which rule put them
/// there, which key may read them, that one of them is in the trash, or that two paths are one blob.</para></summary>
public sealed class Scenario8RestoreTests : IAsyncLifetime
{
    private const string Backup = "backup-1";
    private const string Trashed = "/work/notes/gone.txt";
    private const string DedupA = "/work/reports/twin-a.bin";
    private const string DedupB = "/archive/2026/twin-b.bin";

    private readonly List<string> _scratch = [];
    private PspsFactory _origin = null!;
    private PspsFactory? _restored;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _origin = await PspsFactory.CreateAsync(o => o.CreateDefaultPartition = false);

    public async ValueTask DisposeAsync()
    {
        if (_restored is not null)
        {
            await _restored.DisposeAsync();
        }

        await _origin.DisposeAsync();

        foreach (var directory in _scratch)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                // Temp directory tidiness only.
            }
        }
    }

    [Fact]
    public async Task The_whole_namespace_comes_back_from_a_snapshot_on_a_provider()
    {
        // ── 1. A server with something worth losing ────────────────────────────────────────────────
        foreach (var name in new[] { "local-1", "local-2" })
        {
            await _origin.AddLocalFsPartitionAsync(name);
        }

        await _origin.AddLocalFsPartitionAsync(Backup, tags: ["index-backup"]);

        using var origin = _origin.CreateClient();
        await SeedAsync(origin);

        var filesBefore = await FilesAsync(origin);
        filesBefore.Should().HaveCountGreaterThanOrEqualTo(12);
        var rulesBefore = await RulesAsync(origin);
        var readWriteKey = await _origin.CreateKeyAsync(ApiScope.Rw, "scenario-8-rw");
        var trashIdBefore = await TrashEntryAsync(origin);

        // ── 2-4. Snapshot, lose the server, restore with nothing but a provider and the master key ──
        using var restored = await SnapshotLoseAndRestoreAsync(origin);

        // ── 5. It is the same server ───────────────────────────────────────────────────────────────

        (await FilesAsync(restored)).Should().BeEquivalentTo(filesBefore, "the namespace is the half no provider holds");
        (await RulesAsync(restored)).Should().Be(rulesBefore);
        (await TrashEntryAsync(restored)).Should().Be(trashIdBefore);

        foreach (var path in new[] { DedupA, DedupB })
        {
            using var stat = await restored.GetAsync(HttpExtensions.StatUri(path), Ct);
            stat.StatusCode.Should().Be(HttpStatusCode.OK);
            (await stat.JsonAsync(Ct)).GetProperty("refCount").GetInt32()
                .Should().Be(2, "the two paths share one blob, which only the index records");
        }

        // The second key was minted after the server had one, so it exists only because the snapshot carried
        // it: no bootstrap could have put it back.
        using var asReadWrite = _restored!.CreateClient(readWriteKey);
        using var listed = await asReadWrite.GetAsync(HttpExtensions.ListUri("/", recursive: true), Ct);
        listed.StatusCode.Should().Be(HttpStatusCode.OK);

        // And the bytes are still reachable through the partition config the snapshot carried.
        using var download = await restored.GetAsync(HttpExtensions.ContentUri(DedupA), Ct);
        download.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>FS §20 scenario 8's last step: the snapshot was taken with nothing written after it, so a
    /// rescan of every partition must import nothing, miss nothing, mismatch nothing and conflict on
    /// nothing. It is the sharpest test of the restore there is — the index and the providers have to agree
    /// object for object, and the rescan is the only thing that can say whether they do.</summary>
    [Fact]
    public async Task A_rescan_after_the_restore_finds_nothing_to_reconcile()
    {
        foreach (var name in new[] { "local-1", "local-2" })
        {
            await _origin.AddLocalFsPartitionAsync(name);
        }

        await _origin.AddLocalFsPartitionAsync(Backup, tags: ["index-backup"]);

        using var origin = _origin.CreateClient();
        await SeedAsync(origin);

        using var restored = await SnapshotLoseAndRestoreAsync(origin);

        using var partitions = await restored.GetAsync("/v1/partitions", Ct);
        partitions.StatusCode.Should().Be(HttpStatusCode.OK);

        var names = (await partitions.JsonAsync(Ct)).EnumerateArray()
            .Select(partition => partition.GetProperty("name").GetString()!)
            .ToList();
        names.Should().HaveCount(3);

        foreach (var name in names)
        {
            using var response = await restored.PostAsJsonAsync(
                $"/v1/partitions/{name}/rescan", new { adoptMissingAsDeleted = false }, PspsJsonOptions.Web, Ct);

            var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.Rescan, Ct);
            var job = await JobsHttp.WaitForTerminalAsync(restored, id, Ct);
            job.GetProperty("status").GetString().Should().Be("succeeded", "the job's error was: {0}", job.GetProperty("error"));

            var report = job.GetProperty("result");
            foreach (var count in new[] { "imported", "missing", "mismatched", "conflicts" })
            {
                report.GetProperty(count).GetInt64().Should().Be(0, "{0} on partition {1}", count, name);
            }
        }
    }

    /// <summary>Steps 2-4 of the scenario, which both facts need: take the snapshot, destroy the server and
    /// its data directory, fetch the snapshot straight off a provider with the CLI, and start a new server
    /// on it. Returns a client for the restored server.</summary>
    private async Task<HttpClient> SnapshotLoseAndRestoreAsync(HttpClient origin)
    {
        using (var snapshot = await origin.PostAsync("/v1/index/snapshot", content: null, Ct))
        {
            await JobsHttp.AwaitSuccessAsync(origin, snapshot, JobKinds.IndexSnapshot, Ct);
        }

        // The master key is the one thing an operator keeps off the box.
        var masterKey = await File.ReadAllTextAsync(Path.Combine(_origin.DataDir, "master.key"), Ct);
        await _origin.StopAsync();
        await _origin.DeleteDataDirAsync();
        Directory.Exists(_origin.DataDir).Should().BeFalse("the index is gone; only the providers are left");

        var dataDir = Path.Combine(Path.GetTempPath(), "psps-tests", "scenario8-" + Ulid.NewString());
        Directory.CreateDirectory(dataDir);
        _scratch.Add(dataDir);

        var cli = new CliRunner((_, _) => new HttpClient());
        var restore = await cli.RunAsync(
            Ct, "index", "restore", "--from", "localfs", "--path", _origin.PartitionDir(Backup), "--data-dir", dataDir);

        restore.Exit.Should().Be(ExitCodes.Ok, restore.Err);
        File.Exists(Path.Combine(dataDir, "psps.db")).Should().BeTrue();

        await File.WriteAllTextAsync(Path.Combine(dataDir, "master.key"), masterKey, Ct);

        _restored = await PspsFactory.CreateAsync(options =>
        {
            options.DataDir = dataDir;
            options.CreateDefaultPartition = false;
        });

        return _restored.CreateClient(_origin.AdminToken);
    }

    /// <summary>12 files in nested folders, two placement rules, one trashed file and one deduplicated pair —
    /// everything about a running server that lives ONLY in the index.</summary>
    private async Task SeedAsync(HttpClient client)
    {
        var folders = new[] { "/work/reports", "/work/notes", "/archive/2026", "/media/photos" };
        for (var i = 0; i < 12; i++)
        {
            var path = $"{folders[i % folders.Length]}/file-{i:D2}.bin";
            using var put = await client.PutContentAsync(path, TestData.RandomBytes(2048, seed: 800 + i), ct: Ct);
            put.StatusCode.Should().Be(HttpStatusCode.Created, "uploading {0} should succeed", path);
        }

        // The dedup pair: identical bytes at two paths, which the index records as one blob with two
        // references (FS §8.1).
        var twin = TestData.RandomBytes(4096, seed: 8888);
        foreach (var path in new[] { DedupA, DedupB })
        {
            using var put = await client.PutContentAsync(path, twin, ct: Ct);
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var put = await client.PutContentAsync(Trashed, TestData.RandomBytes(256, seed: 9), ct: Ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var delete = await client.DeleteAsync(HttpExtensions.DeleteUri(Trashed), Ct))
        {
            delete.IsSuccessStatusCode.Should().BeTrue();
        }

        var rules = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos-to-local-2",
                    enabled = true,
                    match = new { pathGlob = "/media/photos/**" },
                    targets = new object[] { new { partition = "local-2" } },
                    fallback = "most-free",
                },
                new
                {
                    name = "archive-to-local-1",
                    enabled = true,
                    match = new { pathGlob = "/archive/**" },
                    targets = new object[] { new { partition = "local-1" } },
                    fallback = "most-free",
                },
            },
        };

        using var putRules = await client.PutAsJsonAsync("/v1/rules", rules, PspsJsonOptions.Web, Ct);
        putRules.EnsureSuccessStatusCode();
    }

    /// <summary>Every live file, as <c>path → sha256</c>: the listing a restore has to reproduce exactly.</summary>
    private static async Task<Dictionary<string, string?>> FilesAsync(HttpClient client)
    {
        using var response = await client.GetAsync(HttpExtensions.ListUri("/", recursive: true, limit: 500), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("kind").GetString() == "file")
            .ToDictionary(
                item => item.GetProperty("path").GetString()!,
                item => item.GetProperty("sha256").GetString(),
                StringComparer.Ordinal);
    }

    private static async Task<string> RulesAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/rules", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return JsonSerializer.Serialize(await response.JsonAsync(Ct));
    }

    /// <summary>The id of the one trashed entry — a deleted file is a row nothing on any provider explains.</summary>
    private static async Task<string> TrashEntryAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/trash?limit=100", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()
            .Should().ContainSingle(e => e.GetProperty("originalPath").GetString() == Trashed)
            .Subject.GetProperty("id").GetString()!;
    }
}

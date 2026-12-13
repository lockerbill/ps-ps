using System.IO.Compression;
using System.Net;
using FluentAssertions;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Security;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Hosting;

/// <summary><c>PSPS_RESTORE_FROM</c> (FS §11, §18, DS §8.8): the server half of a restore — a data directory
/// with no index, a snapshot file, and a start that turns the one into the other.
///
/// <para>What is being proved is that the restored server IS the old server: the same files, the same
/// partitions pointing at the same provider directories, the same API keys. And that it refuses the two ways
/// a restore goes badly wrong — overwriting a live index, and installing one whose secrets this master key
/// cannot read.</para></summary>
public sealed class IndexRestoreTests : IAsyncLifetime
{
    private const string First = "/vol/restore-a.bin";
    private const string Second = "/docs/deep/restore-b.bin";

    private readonly List<string> _scratch = [];
    private PspsFactory _origin = null!;
    private string _snapshot = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _origin = await PspsFactory.CreateAsync();
        await _origin.AddLocalFsPartitionAsync("backup", tags: ["index-backup"]);

        using var client = _origin.CreateClient();
        foreach (var (path, seed) in new[] { (First, 11), (Second, 12) })
        {
            using var put = await client.PutContentAsync(path, TestData.RandomBytes(1024, seed), ct: Ct);
            put.IsSuccessStatusCode.Should().BeTrue("uploading {0} should succeed", path);
        }

        using var response = await client.PostAsync("/v1/index/snapshot", content: null, Ct);
        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.IndexSnapshot, Ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the snapshot's error was: {0}", job.GetProperty("error"));
        _snapshot = job.GetProperty("result").GetProperty("name").GetString()!;
    }

    public async ValueTask DisposeAsync()
    {
        await _origin.DisposeAsync();
        foreach (var directory in _scratch)
        {
            TryDelete(directory);
        }
    }

    /// <summary>The gzip the snapshot job left on the backup partition, as a path on disk — which is exactly
    /// what an operator hands <c>PSPS_RESTORE_FROM</c> after fetching it out of a provider.</summary>
    private string SnapshotFile =>
        Path.Combine(_origin.PartitionDir("backup"), "ps-ps", IndexPaths.Prefix, _snapshot);

    /// <summary>An empty data directory carrying <paramref name="masterKey"/> — the ONLY thing a restore
    /// needs beside the snapshot, because every provider secret in it is encrypted under that key.</summary>
    private string NewDataDir(string? masterKey = null)
    {
        var directory = Path.Combine(Path.GetTempPath(), "psps-tests", "restore-" + Ulid.NewString());
        Directory.CreateDirectory(directory);
        _scratch.Add(directory);

        File.WriteAllText(
            Path.Combine(directory, "master.key"),
            masterKey ?? File.ReadAllText(Path.Combine(_origin.DataDir, "master.key")));

        return directory;
    }

    private static Task<PspsFactory> RestoreAsync(string dataDir, string source) =>
        PspsFactory.CreateAsync(options =>
        {
            options.DataDir = dataDir;
            options.CreateDefaultPartition = false;
            options.RestoreFrom = source;
        });

    private static void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A start that threw part-way never disposed its host, so SQLite may still hold the file. The
            // temp directory is the operating system's problem at that point, not this test's.
        }
    }

    private static async Task<IReadOnlyList<string>> FilePathsAsync(HttpClient client)
    {
        using var response = await client.GetAsync(HttpExtensions.ListUri("/", recursive: true), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return [.. (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()
            .Where(item => item.GetProperty("kind").GetString() == "file")
            .Select(item => item.GetProperty("path").GetString()!)];
    }

    [Fact]
    public async Task A_start_over_an_empty_data_dir_installs_the_snapshot_and_the_old_index_is_back()
    {
        await using var restored = await RestoreAsync(NewDataDir(), SnapshotFile);

        // The admin key of the OLD server: a bootstrap key is only minted into an index that holds none, and
        // this one arrived with every key the original had.
        using var client = restored.CreateClient(_origin.AdminToken);

        (await FilePathsAsync(client)).Should().BeEquivalentTo([First, Second]);

        using var partitions = await client.GetAsync("/v1/partitions", Ct);
        partitions.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = (await partitions.JsonAsync(Ct)).EnumerateArray().ToList();
        rows.Select(p => p.GetProperty("name").GetString()).Should().BeEquivalentTo(["local-1", "backup"]);

        // The provider directories outlived the index, which is the whole point: a health check has to reach
        // them through the config the snapshot carried.
        foreach (var partition in rows)
        {
            using var health = await client.PostAsync($"/v1/partitions/{partition.GetProperty("id").GetString()}/health", null, Ct);
            health.StatusCode.Should().Be(HttpStatusCode.OK);
            (await health.JsonAsync(Ct)).GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
        }
    }

    [Fact]
    public async Task A_plain_db_file_is_installed_by_copy()
    {
        var dataDir = NewDataDir();
        var unpacked = Path.Combine(dataDir, "..", "unpacked-" + Ulid.NewString() + ".db");

        await using (var compressed = File.OpenRead(SnapshotFile))
        await using (var gzip = new GZipStream(compressed, CompressionMode.Decompress))
        await using (var plain = File.Create(unpacked))
        {
            await gzip.CopyToAsync(plain, Ct);
        }

        await using var restored = await RestoreAsync(dataDir, unpacked);

        using var client = restored.CreateClient(_origin.AdminToken);
        (await FilePathsAsync(client)).Should().BeEquivalentTo([First, Second]);

        File.Exists(unpacked).Should().BeTrue("a copy leaves the operator the file they were given");
        File.Delete(unpacked);
    }

    [Fact]
    public async Task An_index_that_is_already_there_is_never_overwritten()
    {
        var dataDir = NewDataDir();
        await File.WriteAllTextAsync(Path.Combine(dataDir, "psps.db"), "a live index nobody meant to lose", Ct);

        var act = async () => await RestoreAsync(dataDir, SnapshotFile);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("index already present");
    }

    [Fact]
    public async Task A_snapshot_taken_under_a_different_master_key_is_refused()
    {
        var foreign = Convert.ToHexStringLower(MasterKey.Generate().Key.Span);

        var act = async () => await RestoreAsync(NewDataDir(foreign), SnapshotFile);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("master key does not match the index");
    }

    [Fact]
    public async Task A_file_that_is_not_there_fails_the_start_rather_than_quietly_starting_empty()
    {
        var missing = Path.Combine(Path.GetTempPath(), "psps-tests", "absent-" + Ulid.NewString() + ".db.gz");

        var act = async () => await RestoreAsync(NewDataDir(), missing);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("PSPS_RESTORE_FROM");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 7 end to end — "set partition <c>r2-old</c> to <c>draining</c> → all its blobs
/// migrate, shares and paths unchanged, <c>drained: true</c>; remove it" — over the real server with three
/// LocalFs partitions and the whole mix a drain has to carry: plain files, a deduplicated pair that must stay
/// one object, and a trashed entry that must keep listing and restoring from wherever it lands.</summary>
public sealed class Scenario7DrainTests : IAsyncLifetime
{
    private const long GiB = 1024L * 1024 * 1024;
    private const int MiB = 1024 * 1024;

    /// <summary>Twenty files of 1–4 MiB, as the scenario says. The last two share content (the dedup pair);
    /// <c>/vol/f05.bin</c> is the one that gets deleted.</summary>
    private const int FileCount = 20;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options => options.CreateDefaultPartition = false);
        await _factory.AddLocalFsPartitionAsync("r2-old", GiB);
        await _factory.AddLocalFsPartitionAsync("keep-1", 4 * GiB);
        await _factory.AddLocalFsPartitionAsync("keep-2", 4 * GiB);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Draining_r2_old_moves_everything_off_it_leaves_every_path_readable_and_lets_it_be_removed()
    {
        using var client = _factory.CreateClient();

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < FileCount; i++)
        {
            var path = $"/vol/f{i:D2}.bin";
            // The last file repeats the one before it, bytes for bytes: identical content is one blob with
            // two references (FS §8.1), which the drain must keep as one object.
            var of = i == FileCount - 1 ? i - 1 : i;
            payloads[path] = TestData.RandomBytes((1 + (of % 4)) * MiB, seed: 7000 + of);
            using var put = await client.PutContentAsync(
                path, payloads[path], request => request.Headers.Add("X-Psps-Partition", "r2-old"), Ct);
            put.IsSuccessStatusCode.Should().BeTrue("uploading {0} should succeed", path);
        }

        var dupA = $"/vol/f{FileCount - 2:D2}.bin";
        var dupB = $"/vol/f{FileCount - 1:D2}.bin";
        (await StatAsync(client, dupA)).GetProperty("refCount").GetInt32().Should().Be(2, "the pair shares one blob");

        const string Deleted = "/vol/f05.bin";
        using (var removed = await client.DeleteAsync(HttpExtensions.DeleteUri(Deleted), Ct))
        {
            removed.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        var usedBefore = await TotalUsedAsync(client);

        // 1. The PATCH is what starts the drain, and it hands back the job to follow.
        string jobId;
        using (var patch = await client.PatchAsJsonAsync("/v1/partitions/r2-old", new { state = "draining" }, Ct))
        {
            patch.StatusCode.Should().Be(HttpStatusCode.OK);
            (await patch.JsonAsync(Ct)).GetProperty("state").GetString().Should().Be("draining");
            patch.Headers.TryGetValues("X-Psps-Job", out var values).Should().BeTrue("the PATCH names the drain it started");
            jobId = values!.Single();
        }

        var job = await JobsHttp.WaitForTerminalAsync(client, jobId, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the drain's error was: {0}", job.GetProperty("error"));
        job.GetProperty("kind").GetString().Should().Be(JobKinds.Drain);

        // 2. The partition is empty and says so.
        var drained = await PartitionAsync(client, "r2-old");
        drained.GetProperty("drained").GetBoolean().Should().BeTrue();
        drained.GetProperty("usedBytes").GetInt64().Should().Be(0);
        drained.GetProperty("state").GetString().Should().Be("draining");

        // 3. Every live path still lists and still downloads exactly what was uploaded, from somewhere else.
        var listed = await ListAsync(client, "/vol");
        listed.Should().HaveCount(FileCount - 1, "every file but the deleted one is still in the tree");

        foreach (var (path, content) in payloads.Where(p => !string.Equals(p.Key, Deleted, StringComparison.Ordinal)))
        {
            var stat = await StatAsync(client, path);
            stat.GetProperty("partition").GetProperty("name").GetString().Should().BeOneOf("keep-1", "keep-2");
            (await client.GetBytesAsync(path, Ct)).Should().Equal(content, "'{0}' reads its own bytes after the drain", path);
        }

        // 4. The dedup pair is still one blob with one object behind it.
        var statA = await StatAsync(client, dupA);
        var statB = await StatAsync(client, dupB);
        statA.GetProperty("refCount").GetInt32().Should().Be(2);
        statB.GetProperty("blobId").GetString().Should().Be(statA.GetProperty("blobId").GetString());
        var dupPartition = statA.GetProperty("partition").GetProperty("name").GetString()!;
        ProviderFile(dupPartition, dupA).Should().BeTrue("the one physical object is at the canonical path");
        ProviderFile(dupPartition, dupB).Should().BeFalse("a reference has no object of its own");

        // 5. The trash entry moved with its slot, lists against its NEW partition, and still restores.
        var entry = (await TrashAsync(client, "/vol/")).Should().ContainSingle().Subject;
        entry.GetProperty("originalPath").GetString().Should().Be(Deleted);
        entry.GetProperty("partition").GetProperty("name").GetString().Should().BeOneOf("keep-1", "keep-2");

        using (var restored = await client.PostAsJsonAsync($"/v1/trash/{entry.GetProperty("id").GetString()}/restore", new { }, Ct))
        {
            restored.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await client.GetBytesAsync(Deleted, Ct)).Should().Equal(payloads[Deleted]);

        // 6. Nothing of ours is left on the provider, and the totals did not move.
        ProviderFiles("r2-old").Should().BeEmpty("the drain deletes each source object after its own commit");
        (await TotalUsedAsync(client)).Should().Be(usedBefore, "a drain moves bytes between partitions; it does not create or destroy any");

        // 7. And now it can go.
        using var deleted = await client.DeleteAsync("/v1/partitions/r2-old", Ct);
        deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    private bool ProviderFile(string partition, string virtualPath) =>
        File.Exists(Path.Combine(_factory.PartitionDir(partition), "ps-ps", virtualPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));

    private string[] ProviderFiles(string partition)
    {
        var root = Path.Combine(_factory.PartitionDir(partition), "ps-ps");
        return Directory.Exists(root) ? Directory.GetFiles(root, "*", SearchOption.AllDirectories) : [];
    }

    private static async Task<JsonElement> StatAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), Ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(Ct);
    }

    private static async Task<JsonElement> PartitionAsync(HttpClient client, string name)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", Ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(Ct);
    }

    private static async Task<List<JsonElement>> ListAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(HttpExtensions.ListUri(path, recursive: true, limit: 200), Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.JsonAsync(Ct);
        return [.. json.GetProperty("items").EnumerateArray().Where(n => n.GetProperty("kind").GetString() == "file")];
    }

    private static async Task<List<JsonElement>> TrashAsync(HttpClient client, string pathPrefix)
    {
        using var response = await client.GetAsync("/v1/trash?limit=100&pathPrefix=" + Uri.EscapeDataString(pathPrefix), Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.JsonAsync(Ct);
        return [.. json.GetProperty("items").EnumerateArray()];
    }

    private static async Task<long> TotalUsedAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/status", Ct);
        response.EnsureSuccessStatusCode();
        var json = await response.JsonAsync(Ct);
        return json.GetProperty("totals").GetProperty("usedBytes").GetInt64();
    }
}

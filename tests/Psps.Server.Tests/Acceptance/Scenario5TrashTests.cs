using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Cli;
using Psps.Core.Jobs;
using Psps.Server.Tests.Cli;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 5 end to end — "overwrite a file, then <c>psps trash list</c> shows the previous
/// content; <c>restore --to</c> recovers it; after 30 days the purge job removes it from the provider" — with
/// the thirty days compressed into a <c>trash.retention</c> of two seconds and the nightly cron driven by
/// hand (<c>SchedulerService.RunOnceAsync</c>, DS §8.9) so the fact is deterministic rather than a wait on
/// the wall clock. The trash listing and the restore go through the real <c>psps</c> CLI, which is what the
/// scenario names; everything else is the REST surface.
///
/// <para>The second fact is the milestone's used-bytes criterion: a trashed file still occupies its
/// partition (DS §8.4 — only a purge decrements), a restore must not make it count twice, and the purge is
/// the one moment the number comes back down.</para></summary>
public sealed class Scenario5TrashTests : IAsyncLifetime
{
    /// <summary>FS §20.5's thirty days, compressed. Two seconds is long enough that the delay below is a
    /// real wait rather than a race, and short enough not to slow the suite down.</summary>
    private const string Retention = "00:00:02";

    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.ExtraConfig["Trash:Retention"] = Retention;

            // Every minute, so a hand-advanced "now" always has an occurrence to offer. The scheduler's
            // baseline is in-memory and shared with the hosted loop, so driving it here also stops the loop's
            // own real-time ticks from firing again behind the test's back.
            options.ExtraConfig["Trash:PurgeSchedule"] = "* * * * *";
        });

        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The scenario itself, in one run: overwrite, list, restore somewhere else, overwrite again,
    /// let the retention lapse, and watch the scheduled <c>trash-purge</c> take the object off the provider
    /// and the bytes off the partition.</summary>
    [Fact]
    public async Task Overwrite_lists_in_the_trash_restores_elsewhere_and_is_purged_after_the_retention()
    {
        var version1 = TestData.RandomBytes(1024, seed: 9051);
        var version2 = TestData.RandomBytes(2048, seed: 9052);
        var version3 = TestData.RandomBytes(4096, seed: 9053);

        using var client = _factory.CreateClient();

        await PutAsync(client, "/vol/doc.txt", version1);
        await PutAsync(client, "/vol/doc.txt", version2);

        // 1. `psps trash list` shows the previous content, and says it got there by being overwritten.
        var overwritten = await CliTrashEntryAsync("/vol/doc.txt");
        overwritten.GetProperty("reason").GetString().Should().Be("overwrite");
        overwritten.GetProperty("size").GetInt64().Should().Be(version1.Length);
        var restoredId = overwritten.GetProperty("id").GetString()!;

        // 2. `restore --to` recovers it beside the file that replaced it, and both are readable.
        var restore = await _cli.RunAsync(Ct, "trash", "restore", restoredId, "--to", "ps:/vol/doc-old.txt");
        restore.Exit.Should().Be(ExitCodes.Ok, restore.Err);

        (await client.GetBytesAsync("/vol/doc.txt", Ct)).Should().Equal(version2);
        (await client.GetBytesAsync("/vol/doc-old.txt", Ct)).Should().Equal(version1, "the restored file is the previous content byte for byte");
        (await TrashItemsAsync(client, "/vol/")).Should().BeEmpty("a restored entry leaves the trash");

        // 3. Overwrite the restored copy, so there is a fresh entry with a provider object of its own to
        // watch the purge remove.
        await PutAsync(client, "/vol/doc-old.txt", version3);

        var expiring = await CliTrashEntryAsync("/vol/doc-old.txt");
        var expiringId = expiring.GetProperty("id").GetString()!;
        expiring.GetProperty("size").GetInt64().Should().Be(version1.Length);

        var slot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", ".psps-trash", expiringId);
        SlotFileCount(slot).Should().Be(2, "the trashed object and its .psps-meta.json sidecar are in the slot");

        var usedBeforePurge = await UsedBytesAsync(client, "local-1");

        // 4. "After 30 days": let the two-second retention lapse, then give the cron a tick.
        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        var job = await DriveTrashPurgeAsync(client);
        job.GetProperty("status").GetString().Should().Be("succeeded");

        (await TrashItemsAsync(client, "/vol/")).Should().BeEmpty("the expired entry is gone from the trash");
        SlotFileCount(slot).Should().Be(0, "the purge takes the object and its sidecar off the provider");
        (await UsedBytesAsync(client, "local-1")).Should().Be(usedBeforePurge - version1.Length, "the purge is what gives the bytes back");

        // The files the scenario still expects to be there are untouched by any of it.
        (await client.GetBytesAsync("/vol/doc.txt", Ct)).Should().Equal(version2);
        (await client.GetBytesAsync("/vol/doc-old.txt", Ct)).Should().Equal(version3);
    }

    /// <summary>IP M6's "trashed bytes counted in <c>used_bytes</c>": the number only ever moves when content
    /// arrives or a purge removes it — a delete, a restore and a second delete all leave it exactly where the
    /// upload put it, because a trashed node is still a reference to a blob that is still on the provider.</summary>
    [Fact]
    public async Task Trashed_bytes_stay_in_used_bytes_until_the_purge_and_a_restore_never_counts_twice()
    {
        const int OneMiB = 1024 * 1024;
        var payload = TestData.RandomBytes(OneMiB, seed: 9054);

        using var client = _factory.CreateClient();

        var beforeUpload = await UsedBytesAsync(client, "local-1");
        await PutAsync(client, "/vol/used/big.bin", payload);

        var afterUpload = await UsedBytesAsync(client, "local-1");
        afterUpload.Should().Be(beforeUpload + OneMiB);

        using (var deleted = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/used/big.bin"), Ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        (await UsedBytesAsync(client, "local-1"))
            .Should().Be(afterUpload, "a trashed file still occupies the partition — only a purge decrements (DS §8.4)");

        var entry = (await TrashItemsAsync(client, "/vol/used/")).Should().ContainSingle().Subject;
        var id = entry.GetProperty("id").GetString()!;

        using (var restored = await client.PostAsJsonAsync($"/v1/trash/{id}/restore", new { }, Ct))
        {
            restored.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        (await UsedBytesAsync(client, "local-1"))
            .Should().Be(afterUpload, "restoring moves an object back into the tree; it does not add a second copy");
        (await client.GetBytesAsync("/vol/used/big.bin", Ct)).Should().Equal(payload);

        using (var deletedAgain = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/used/big.bin"), Ct))
        {
            deletedAgain.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        await Task.Delay(TimeSpan.FromSeconds(2.5), Ct);
        await DriveTrashPurgeAsync(client);

        (await TrashItemsAsync(client, "/vol/used/")).Should().BeEmpty();
        (await UsedBytesAsync(client, "local-1"))
            .Should().Be(beforeUpload, "the purge gives back exactly what the upload took");
    }

    /// <summary>The files a trash slot holds. The purge deletes the object and the sidecar, not the folder
    /// they sat in: an emptied <c>.psps-trash/&lt;nodeId&gt;/</c> directory is left behind on a filesystem
    /// provider (key-value providers have no such folder at all), which is why the count is the fact and not
    /// <c>Directory.Exists</c>.</summary>
    private static int SlotFileCount(string slot) =>
        Directory.Exists(slot) ? Directory.GetFiles(slot, "*", SearchOption.AllDirectories).Length : 0;

    private async Task PutAsync(HttpClient client, string path, byte[] content)
    {
        using var response = await client.PutContentAsync(path, content, ct: Ct);
        response.IsSuccessStatusCode.Should().BeTrue("PUT {0} answered {1}", path, response.StatusCode);
    }

    /// <summary>The single <c>psps trash list --json</c> row whose <c>originalPath</c> is
    /// <paramref name="originalPath"/> — the scenario's own listing command, not the REST one.</summary>
    private async Task<JsonElement> CliTrashEntryAsync(string originalPath)
    {
        var listed = await _cli.RunAsync(Ct, "--json", "trash", "list", "--limit", "100");
        listed.Exit.Should().Be(ExitCodes.Ok, listed.Err);

        return JsonDocument.Parse(listed.Out).RootElement.GetProperty("items")
            .EnumerateArray()
            .Should().ContainSingle(e => e.GetProperty("originalPath").GetString() == originalPath).Subject;
    }

    private async Task<List<JsonElement>> TrashItemsAsync(HttpClient client, string pathPrefix)
    {
        using var response = await client.GetAsync("/v1/trash?limit=100&pathPrefix=" + Uri.EscapeDataString(pathPrefix), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()];
    }

    private async Task<long> UsedBytesAsync(HttpClient client, string partitionName)
    {
        using var response = await client.GetAsync("/v1/status", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.JsonAsync(Ct)).GetProperty("partitions").EnumerateArray()
            .Single(p => p.GetProperty("name").GetString() == partitionName)
            .GetProperty("usedBytes")
            .GetInt64();
    }

    /// <summary>Drives the cron by hand and waits for the <c>trash-purge</c> it enqueues to finish.
    ///
    /// <para>The first call only sets the scheduler's baseline (DS §8.9: a fresh process never replays the
    /// occurrences it missed), so every later pass hands it a "now" a minute further on, which is one more
    /// <c>* * * * *</c> occurrence. The job itself is picked up by the real runner loop, so the wait is on
    /// <c>GET /v1/jobs?kind=trash-purge</c> — and only on a job this call did not already see, because the
    /// hosted loop's own tick may have run one earlier.</para></summary>
    private async Task<JsonElement> DriveTrashPurgeAsync(HttpClient client)
    {
        var alreadySeen = (await PurgeJobsAsync(client)).Select(j => j.GetProperty("id").GetString()!).ToHashSet(StringComparer.Ordinal);

        var scheduler = _factory.Services.GetRequiredService<SchedulerService>();
        var cronNow = DateTimeOffset.UtcNow;
        await scheduler.RunOnceAsync(cronNow, Ct);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            cronNow = cronNow.AddMinutes(1);
            await scheduler.RunOnceAsync(cronNow, Ct);

            foreach (var job in await PurgeJobsAsync(client))
            {
                if (!alreadySeen.Contains(job.GetProperty("id").GetString()!) &&
                    job.GetProperty("status").GetString() is "succeeded" or "failed" or "cancelled")
                {
                    return job;
                }
            }

            await Task.Delay(100, Ct);
        }

        throw new TimeoutException("No trash-purge job finished within 60 seconds.");
    }

    private async Task<List<JsonElement>> PurgeJobsAsync(HttpClient client)
    {
        using var response = await client.GetAsync($"/v1/jobs?kind={JobKinds.TrashPurge}&limit=100", Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()];
    }
}

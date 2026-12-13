using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>IP M6's crash-safety criterion, over HTTP against a provider that really does fail: an overwrite
/// trashes the previous content BEFORE the new object is moved into place (DS §6.1 steps 8 → 10), so a
/// failure at that seam can lose the write but can never destroy what was there.
///
/// <para>The fault is injected on the FINAL move only — the trash move targets <c>.psps-trash/…</c> and has
/// to succeed, or there would be nothing to prove — together with the temp object's cleanup delete, so the
/// <c>.psps-upload-*</c> temporary survives as the orphan the scheduled <c>upload-cleanup</c> job exists to
/// sweep (DS §6.3, FS §7).</para>
///
/// <para>The other half of the seam — an index commit that fails after the object has already been moved
/// into place — cannot be reached over HTTP, because the transaction is not a provider call anything can
/// break from outside. It is pinned in Core by
/// <c>UploadCommitterTrashTests.An_overwrite_whose_commit_fails_keeps_the_old_content_in_the_trash_and_deletes_the_new_object</c>.</para></summary>
public sealed class OverwriteCrashSafetyTests : IAsyncLifetime
{
    private const string Partition = "faulty-overwrite";

    /// <summary>The <c>upload-cleanup</c> sweep only touches a temporary older than <c>upload.sessionTtl</c>
    /// ("unknown age" is not "old", and neither is "a second old"), so the TTL has to be short enough for a
    /// test to outlive it with a bounded delay.</summary>
    private const string SessionTtl = "00:00:01";

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Partition);

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;

            // The only partition, so placement has nowhere else to put the upload and the failure is the
            // one the test injected rather than a fallback to somewhere healthy.
            options.CreateDefaultPartition = false;
            options.ExtraConfig["Upload:SessionTtl"] = SessionTtl;
        });

        await _factory.AddPartitionAsync(Partition, "localfs-faulty");
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        await _factory.DisposeAsync();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ProviderRoot => Path.Combine(_factory.PartitionDir(Partition), "ps-ps");

    [Fact]
    public async Task An_overwrite_whose_final_move_fails_leaves_the_previous_content_recoverable_in_the_trash()
    {
        var original = TestData.RandomBytes(4096, seed: 9061);
        var replacement = TestData.RandomBytes(8192, seed: 9062);

        using var client = _factory.CreateClient();

        using (var first = await client.PutContentAsync("/vol/a.txt", original, ct: Ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        FaultOnFinalMoveAndDiscard();

        using (var overwrite = await client.PutContentAsync("/vol/a.txt", replacement, ct: Ct))
        {
            overwrite.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "a provider that cannot complete the move is a 503, not a silent success");
            (await Envelope.ReadAsync(overwrite, Ct)).Code.Should().Be("ProviderError");
        }

        // The fault has done its work; from here the provider has to be healthy again for the assertions
        // themselves (the sweep deletes, the restore moves) to mean anything.
        FaultyAdapterControl.For(Partition).FaultInjector = null;

        // 1. The path is empty — the previous content moved out before the new one failed to move in.
        using (var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/a.txt"), Ct))
        {
            stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // 2. ...and it is all in the trash, with the size and the reason that say where it came from.
        var entry = (await TrashItemsAsync(client, "/vol/")).Should().ContainSingle().Subject;
        entry.GetProperty("originalPath").GetString().Should().Be("/vol/a.txt");
        entry.GetProperty("reason").GetString().Should().Be("overwrite");
        entry.GetProperty("size").GetInt64().Should().Be(original.Length);
        var entryId = entry.GetProperty("id").GetString()!;

        // 3. The failed upload's temporary is still on the provider, and nothing else was removed: the trash
        // slot holds the object and its sidecar, and no file sits at the virtual path any more.
        var beforeSweep = ProviderFiles();
        var temporaries = beforeSweep.Where(f => Path.GetFileName(f).StartsWith(".psps-upload-", StringComparison.Ordinal)).ToList();
        temporaries.Should().ContainSingle("the failed commit left exactly one temporary behind");
        beforeSweep.Should().Contain(Path.Combine(ProviderRoot, ".psps-trash", entryId, "a.txt"));
        beforeSweep.Should().Contain(Path.Combine(ProviderRoot, ".psps-trash", entryId, ".psps-meta.json"));

        // 4. The scheduled upload-cleanup takes the temporary and NOTHING else.
        await Task.Delay(TimeSpan.FromSeconds(1.5), Ct);
        await RunUploadCleanupAsync(client);

        ProviderFiles().Should().BeEquivalentTo(beforeSweep.Except(temporaries), "the sweep is allowed the temporary and nothing else");

        // 5. And the whole point: the previous content comes back, byte for byte.
        using (var restored = await client.PostAsJsonAsync($"/v1/trash/{entryId}/restore", new { }, Ct))
        {
            restored.StatusCode.Should().Be(HttpStatusCode.OK);
            (await restored.JsonAsync(Ct)).GetProperty("path").GetString().Should().Be("/vol/a.txt");
        }

        (await client.GetBytesAsync("/vol/a.txt", Ct)).Should().Equal(original);
    }

    /// <summary>Breaks the temp → final move and the discard that would otherwise tidy the temporary away.
    ///
    /// <para>The injector is handed the DESTINATION of a move, so "not under <c>.psps-trash/</c>" is exactly
    /// "the step-10 move into place" and leaves the step-8 trash move working. <c>delete</c> carries a
    /// <c>ProviderRef</c> rather than a path, so it can only be faulted wholesale — which is what is wanted
    /// here: a provider that cannot move is not going to manage the cleanup delete either, and that is how
    /// the orphaned temporary the sweep exists for comes about.</para></summary>
    private static void FaultOnFinalMoveAndDiscard() =>
        FaultyAdapterControl.For(Partition).FaultInjector = (op, path) => op switch
        {
            FaultyAdapter.OpMove when path?.Value.Contains(".psps-trash", StringComparison.Ordinal) != true =>
                new StorageUnavailableException("localfs-faulty", "the provider went away mid-commit"),
            FaultyAdapter.OpDelete => new StorageUnavailableException("localfs-faulty", "the provider went away mid-commit"),
            _ => null,
        };

    private List<string> ProviderFiles() =>
        Directory.Exists(ProviderRoot)
            ? [.. Directory.GetFiles(ProviderRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)]
            : [];

    private async Task<List<JsonElement>> TrashItemsAsync(HttpClient client, string pathPrefix)
    {
        using var response = await client.GetAsync("/v1/trash?limit=100&pathPrefix=" + Uri.EscapeDataString(pathPrefix), Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return [.. (await response.JsonAsync(Ct)).GetProperty("items").EnumerateArray()];
    }

    /// <summary>Enqueues the real <c>upload-cleanup</c> handler through <see cref="JobService"/> and waits for
    /// the server's own runner to finish it. The scheduler is not involved: this job's schedule is a
    /// ten-minute cron nothing here wants to wind forward, and what the fact is about is the handler's
    /// sweep, not the clock that normally starts it.</summary>
    private async Task RunUploadCleanupAsync(HttpClient client)
    {
        string id;
        using (var scope = _factory.Services.CreateScope())
        {
            var jobs = scope.ServiceProvider.GetRequiredService<JobService>();
            id = (await jobs.EnqueueAsync(new EnqueueJob(JobKinds.UploadCleanup, new { }, [], []), Ct)).Id;
        }

        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the cleanup job's error was: {0}", job.GetProperty("error"));
    }
}

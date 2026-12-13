using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Hosting;

/// <summary>The scheduled half of the runner loop (DS §8.9): the server registers a handler for every
/// scheduled kind, and a cron tick really does reach one of them — here the <c>trash-purge</c> that replaces
/// the M3 <c>UploadCleanupService</c> stand-in's timer.</summary>
public sealed class JobsHostedServiceTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.ExtraConfig["Trash:Retention"] = "00:00:01";
            options.ExtraConfig["Trash:PurgeSchedule"] = "* * * * *";
        });

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public void Every_scheduled_kind_has_a_handler()
    {
        using var scope = _factory.Services.CreateScope();

        scope.ServiceProvider.GetServices<IJobHandler>().Select(h => h.Kind)
            .Should().Contain([JobKinds.TrashPurge, JobKinds.UploadCleanup]);
    }

    [Fact]
    public async Task A_cron_tick_enqueues_the_trash_purge_and_the_runner_empties_the_trash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/purge-me.bin", TestData.RandomBytes(64, seed: 61), ct: ct)) { }

        using (var delete = await client.DeleteAsync("/v1/files?path=%2Fvol%2Fpurge-me.bin", ct))
        {
            delete.IsSuccessStatusCode.Should().BeTrue();
        }

        var trashRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", ".psps-trash");
        TrashedFileCount(trashRoot).Should().Be(2, "the object and its sidecar are in a trash slot");

        // The scheduler's baseline is the first tick's `now`; every later tick is a minute on, so each pass of
        // the poll offers it another "* * * * *" occurrence. Retention is a second, so the first pass that
        // lands after the delete purges — but which pass that is depends on real wall-clock timing.
        var scheduler = _factory.Services.GetRequiredService<SchedulerService>();
        var cronNow = DateTimeOffset.UtcNow;
        await scheduler.RunOnceAsync(cronNow, ct);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            cronNow = cronNow.AddMinutes(1);
            await scheduler.RunOnceAsync(cronNow, ct);

            if (TrashedFileCount(trashRoot) == 0)
            {
                break;
            }

            await Task.Delay(200, ct);
        }

        TrashedFileCount(trashRoot).Should().Be(0, "the scheduled trash-purge ran and purged the expired entry");
    }

    private static int TrashedFileCount(string trashRoot) =>
        Directory.Exists(trashRoot) ? Directory.GetFiles(trashRoot, "*", SearchOption.AllDirectories).Length : 0;
}

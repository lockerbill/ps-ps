using System.Net;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>End-to-end health checks over the real server (task-6-brief.md; FS §4.3, contracts.md "Health
/// checks"): the on-demand endpoint's breaker, its interaction with downloads and placement, the immediate
/// auth-failure path, and the scheduled background sweep observing a settings-driven interval.</summary>
public sealed class HealthTests : IAsyncLifetime
{
    /// <summary>Caps <c>local-1</c> so the (uncapped, drive-sized) faulty partitions this class creates
    /// always sort ahead of it while healthy — the same trick <c>FallbackTests</c> uses.</summary>
    private const long Local1Capacity = 1024L * 1024 * 1024;

    private readonly List<string> _faultyPartitions = [];

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.PartitionCapacityBytes = Local1Capacity;

            // Pin the scheduled sweep past the life of this class, the way FallbackTests does: every fact
            // sharing this factory asks for its checks by name, and a sweep landing mid-fact would clear or
            // add a health failure the fact is asserting on. The facts below that DO want a sweep build
            // their own factory with their own interval.
            options.ExtraConfig["Health:Interval"] = "12:00:00";
        });

    public async ValueTask DisposeAsync()
    {
        foreach (var name in _faultyPartitions)
        {
            FaultyAdapterControl.Reset(name);
        }

        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Three_failed_health_checks_flip_the_partition_unreachable_block_downloads_and_skip_placement_then_recover()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await AddFaultyPartitionAsync("health-1");
        var id = created.GetProperty("id").GetString()!;

        using var client = _factory.CreateClient();

        using (var put = await client.PutContentAsync("/vol/first.bin", TestData.RandomBytes(16), ct: ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
            put.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("health-1", "the faulty partition must sort ahead of local-1 while healthy");
        }

        Fault("health-1", FaultyAdapter.OpHealth, new StorageUnavailableException("localfs-faulty", "provider down"));

        for (var i = 0; i < 3; i++)
        {
            using var response = await client.PostAsync($"/v1/partitions/{id}/health", null, ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var afterThree = await GetPartitionAsync(client, id, ct);
        afterThree.GetProperty("state").GetString().Should().Be("unreachable");
        afterThree.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();

        using (var download = await client.GetAsync(HttpExtensions.ContentUri("/vol/first.bin"), ct))
        {
            download.StatusCode.Should().Be((HttpStatusCode)503);
            var envelope = await Envelope.ReadAsync(download, ct);
            envelope.Code.Should().Be("PartitionUnavailable");
            envelope.Message.Should().Contain("health-1");
        }

        using (var put = await client.PutContentAsync("/vol/second.bin", TestData.RandomBytes(16), ct: ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
            put.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1", "placement must skip an unreachable partition");
        }

        FaultyAdapterControl.For("health-1").FaultInjector = null;
        using var recover = await client.PostAsync($"/v1/partitions/{id}/health", null, ct);
        var recovered = await recover.JsonAsync(ct);
        recovered.GetProperty("state").GetString().Should().Be("active");
        recovered.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task An_auth_failure_flips_the_partition_unreachable_immediately()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await AddFaultyPartitionAsync("health-auth");
        var id = created.GetProperty("id").GetString()!;

        Fault("health-auth", FaultyAdapter.OpHealth, new StorageAuthException("localfs-faulty", "bad credentials"));

        using var client = _factory.CreateClient();
        using var response = await client.PostAsync($"/v1/partitions/{id}/health", null, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var partition = await response.JsonAsync(ct);
        partition.GetProperty("state").GetString().Should().Be("unreachable", "a single auth failure trips the breaker, no waiting for a third");
        partition.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();
        partition.GetProperty("health").GetProperty("authFailure").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task The_background_sweep_flips_a_faulty_partition_unreachable_within_the_configured_interval()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            // 10 s minimum is a settings-catalog rule for PATCH /v1/config only — the hosted service itself
            // must accept any positive interval straight out of configuration.
            options.ExtraConfig["Health:Interval"] = "00:00:01";
        });

        FaultyAdapterControl.Reset("health-sweep");
        try
        {
            var created = await factory.AddPartitionAsync("health-sweep", "localfs-faulty");
            var id = created.GetProperty("id").GetString()!;

            FaultyAdapterControl.For("health-sweep").FaultInjector = (op, _) =>
                string.Equals(op, FaultyAdapter.OpHealth, StringComparison.Ordinal)
                    ? new StorageUnavailableException("localfs-faulty", "provider down")
                    : null;

            using var client = factory.CreateClient();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            JsonElement partition;

            do
            {
                using var response = await client.GetAsync($"/v1/partitions/{id}", ct);
                response.StatusCode.Should().Be(HttpStatusCode.OK);
                partition = await response.JsonAsync(ct);

                if (string.Equals(partition.GetProperty("state").GetString(), "unreachable", StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(200, ct);
            }
            while (DateTime.UtcNow < deadline);

            partition.GetProperty("state").GetString().Should().Be("unreachable", "the background sweep must have flipped it within the deadline");
        }
        finally
        {
            FaultyAdapterControl.Reset("health-sweep");
        }
    }

    [Fact]
    public async Task An_upload_failure_triggers_a_debounced_on_demand_health_check()
    {
        var ct = TestContext.Current.CancellationToken;

        await using var factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.CreateDefaultPartition = false;

            // Only the out-of-band check this fact triggers may run; a scheduled sweep would be a second,
            // unaccounted failure against the three-strikes rule it is measuring.
            options.ExtraConfig["Health:Interval"] = "12:00:00";
        });

        FaultyAdapterControl.Reset("health-trigger");
        try
        {
            var created = await factory.AddPartitionAsync("health-trigger", "localfs-faulty");
            var id = created.GetProperty("id").GetString()!;
            var initialCheckedAt = created.GetProperty("health").GetProperty("checkedAt").GetString();

            var healthHits = 0;
            FaultyAdapterControl.For("health-trigger").FaultInjector = (op, _) =>
            {
                if (string.Equals(op, FaultyAdapter.OpPut, StringComparison.Ordinal))
                {
                    return new StorageUnavailableException("localfs-faulty", "provider down");
                }

                if (string.Equals(op, FaultyAdapter.OpHealth, StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref healthHits);
                }

                return null;
            };

            using var client = factory.CreateClient();

            using (var put = await client.PutContentAsync("/vol/trigger.bin", TestData.RandomBytes(16), ct: ct))
            {
                put.StatusCode.Should().Be((HttpStatusCode)503, "the mid-body outage has no fallback partition to land on");
            }

            // Poll health.checkedAt for a CHANGE, without ever calling POST /health ourselves — that proves
            // the on-demand trigger, not this test, ran the check (within the 3 s the ruling asks for).
            var deadline = DateTime.UtcNow.AddSeconds(3);
            string? checkedAtNow;
            do
            {
                var partition = await GetPartitionAsync(client, id, ct);
                checkedAtNow = partition.GetProperty("health").GetProperty("checkedAt").GetString();
                if (!string.Equals(checkedAtNow, initialCheckedAt, StringComparison.Ordinal))
                {
                    break;
                }

                await Task.Delay(100, ct);
            }
            while (DateTime.UtcNow < deadline);

            checkedAtNow.Should().NotBe(initialCheckedAt, "the on-demand trigger must have run a check within the deadline, with no POST /health call");
            healthHits.Should().Be(1);

            // A second upload failure inside the debounce window (default 5 s) must not enqueue a second
            // check.
            using (var put2 = await client.PutContentAsync("/vol/trigger2.bin", TestData.RandomBytes(16), ct: ct))
            {
                put2.StatusCode.Should().Be((HttpStatusCode)503);
            }

            await Task.Delay(500, ct);
            healthHits.Should().Be(1, "a second failure inside the debounce window must not produce a second check");
        }
        finally
        {
            FaultyAdapterControl.Reset("health-trigger");
        }
    }

    private async Task<JsonElement> AddFaultyPartitionAsync(string name)
    {
        // Reset first: the control registry is process-wide, and partition creation itself runs a health
        // check and a root EnsureFolder through the very adapter the test is about to break.
        FaultyAdapterControl.Reset(name);
        _faultyPartitions.Add(name);
        return await _factory.AddPartitionAsync(name, "localfs-faulty");
    }

    private static void Fault(string partitionName, string op, StorageException exception) =>
        FaultyAdapterControl.For(partitionName).FaultInjector = (actual, _) =>
            string.Equals(actual, op, StringComparison.Ordinal) ? exception : null;

    private static async Task<JsonElement> GetPartitionAsync(HttpClient client, string id, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/v1/partitions/{id}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }
}

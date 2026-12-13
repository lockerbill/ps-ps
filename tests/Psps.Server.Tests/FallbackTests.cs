using System.Net;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>End-to-end placement fallback over the real server (FS §5.4 step 6): a <c>localfs-faulty</c>
/// partition whose provider calls can be made to fail on demand, alongside the plain <c>local-1</c>.</summary>
public sealed class FallbackTests : IAsyncLifetime
{
    /// <summary>Caps <c>local-1</c> so the (uncapped, drive-sized) faulty partition always has more free
    /// space and is therefore always the first candidate the engine offers.</summary>
    private const long Local1Capacity = 1024L * 1024 * 1024;

    private readonly List<string> _faultyPartitions = [];

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.PartitionCapacityBytes = Local1Capacity;

            // Pin the scheduled health sweep well past the life of this class. Every fact here depends on
            // no check running except the ones it asks for by name: a sweep landing mid-fact would clear a
            // capacity shrink (FS §5.4 step 6) or lift a fault a fact is still relying on. That was true
            // of the five-minute default too, but only by luck — this makes it the test's own decision.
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
    public async Task Prepare_step_quota_failure_falls_back_to_the_next_partition_and_shrinks_the_capacity()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await AddFaultyPartitionAsync("faulty-prepare");
        var capacityBefore = created.GetProperty("capacityBytes").GetInt64();
        capacityBefore.Should().BeGreaterThan(Local1Capacity, "the faulty partition must sort ahead of local-1");

        Fault("faulty-prepare", FaultyAdapter.OpEnsureFolder);

        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync("/vol/fallback.bin", TestData.RandomBytes(4096), ct: ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");

        var partition = await GetPartitionAsync(client, "faulty-prepare", ct);
        partition.GetProperty("capacityShrunkBytes").GetInt64()
            .Should().Be(partition.GetProperty("usedBytes").GetInt64(), "a quota failure records a capacity shrink at what is already used");
        partition.GetProperty("capacityBytes").GetInt64()
            .Should().Be(capacityBefore, "the shrink has its own column and never overwrites the provider's reading");
        partition.GetProperty("reservedBytes").GetInt64().Should().Be(0);

        // The upload path records the failed check itself (RecordHealthAsync ok: false), which is why this
        // holds even though a quota failure requests no on-demand check at all.
        partition.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task A_capacity_shrink_beats_a_user_override_until_a_health_check_lifts_it()
    {
        var ct = TestContext.Current.CancellationToken;

        // The override is the figure every capacity consumer reads, so a shrink written into capacity_bytes
        // used to be a silent no-op here (I1). 4 GiB keeps it ahead of local-1 in the placement order.
        const long CapacityOverride = 4L * 1024 * 1024 * 1024;
        var created = await AddFaultyPartitionAsync("faulty-override", CapacityOverride);
        created.GetProperty("capacityOverrideBytes").GetInt64().Should().Be(CapacityOverride);

        Fault("faulty-override", FaultyAdapter.OpEnsureFolder);

        using var client = _factory.CreateClient();
        using var first = await client.PutContentAsync("/vol/override-1.bin", TestData.RandomBytes(4096), ct: ct);
        first.StatusCode.Should().Be(HttpStatusCode.Created);
        first.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");

        var shrunk = await GetPartitionAsync(client, "faulty-override", ct);
        shrunk.GetProperty("capacityShrunkBytes").GetInt64().Should().Be(0);
        shrunk.GetProperty("capacityOverrideBytes").GetInt64()
            .Should().Be(CapacityOverride, "the user's override is not the upload path's to rewrite");

        // Placement now refuses it outright: the effective capacity is the shrink, so there is no free space.
        var rejection = await EvaluateRejectionAsync(client, "faulty-override", 4096, ct);
        rejection.Should().StartWith("free ").And.Contain(" < ", "the engine rejects it on free space, not on state");

        // A successful health check lifts the shrink (FS 5.4 step 6) and the override stands again. The
        // injector is cleared in place rather than through Reset: the server already built and cached this
        // partition's adapter, and that instance holds the very settings object Reset would only unregister.
        FaultyAdapterControl.For("faulty-override").FaultInjector = null;
        using (var health = await client.PostAsync("/v1/partitions/faulty-override/health", null, ct))
        {
            health.StatusCode.Should().Be(HttpStatusCode.OK);
            var afterCheck = await health.JsonAsync(ct);
            afterCheck.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
            afterCheck.GetProperty("capacityShrunkBytes").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        }

        // A different payload from override-1.bin: identical bytes would be a dedup hit, which skips
        // placement entirely and would report the existing blob's partition.
        using var second = await client.PutContentAsync("/vol/override-2.bin", TestData.RandomBytes(4096, seed: 4712), ct: ct);
        second.StatusCode.Should().Be(HttpStatusCode.Created);
        second.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which
            .Should().Be("faulty-override", "with the shrink lifted the override puts it back at the front");
    }

    [Fact]
    public async Task Quota_failure_mid_body_returns_507_and_leaves_nothing_behind()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await AddFaultyPartitionAsync("faulty-body");
        created.GetProperty("capacityBytes").GetInt64()
            .Should().BeGreaterThan(Local1Capacity, "the faulty partition must be the one the upload lands on");

        Fault("faulty-body", FaultyAdapter.OpPut);

        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync("/vol/mid-body.bin", TestData.RandomBytes(4096), ct: ct);

        // The body was already being consumed, so there is no second attempt (constraints.md).
        response.StatusCode.Should().Be((HttpStatusCode)507);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("InsufficientStorage");

        var uploadDir = Path.Combine(_factory.PartitionDir("faulty-body"), "ps-ps", "vol");
        var temporaries = Directory.Exists(uploadDir) ? Directory.GetFiles(uploadDir, ".psps-upload-*") : [];
        temporaries.Should().BeEmpty("the temp object is deleted on the way out");

        var partition = await GetPartitionAsync(client, "faulty-body", ct);
        partition.GetProperty("reservedBytes").GetInt64().Should().Be(0);
        partition.GetProperty("usedBytes").GetInt64().Should().Be(0);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/mid-body.bin"), ct);
        stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>M2 carry-forward: <see cref="FaultyAdapterControl.Reset"/> has to clear the settings object
    /// itself, not just unregister it. The server builds its adapters lazily and caches them
    /// (<c>AdapterRegistry</c>), and a <see cref="FaultyAdapter"/> captures its
    /// <see cref="FaultyAdapterSettings"/> at construction time — so dropping the dictionary entry left the
    /// already-cached adapter happily faulting with the settings it still held, and the only way back was a
    /// config edit to re-key the cache. Nothing here touches the partition row between the two uploads.</summary>
    [Fact]
    public async Task Reset_clears_an_injected_fault_for_an_adapter_the_server_has_already_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        var created = await AddFaultyPartitionAsync("faulty-reset");
        created.GetProperty("capacityBytes").GetInt64()
            .Should().BeGreaterThan(Local1Capacity, "the faulty partition must be the first candidate both times");

        // An availability failure rather than a quota one: a quota failure would record a capacity shrink
        // that keeps this partition out of the running afterwards, and this fact is about the fault switch
        // alone.
        FaultyAdapterControl.For("faulty-reset").FaultInjector = (op, _) =>
            string.Equals(op, FaultyAdapter.OpEnsureFolder, StringComparison.Ordinal)
                ? new StorageUnavailableException("localfs-faulty", "provider is down")
                : null;

        using var client = _factory.CreateClient();
        using (var faulted = await client.PutContentAsync("/vol/reset-1.bin", TestData.RandomBytes(4096, seed: 5101), ct: ct))
        {
            faulted.StatusCode.Should().Be(HttpStatusCode.Created);
            faulted.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which
                .Should().Be("local-1", "the fault must really be live — and the server has now cached this partition's adapter");
        }

        FaultyAdapterControl.Reset("faulty-reset");

        // A different payload: identical bytes would be a dedup hit, which skips placement entirely.
        using var recovered = await client.PutContentAsync("/vol/reset-2.bin", TestData.RandomBytes(4096, seed: 5102), ct: ct);
        recovered.StatusCode.Should().Be(HttpStatusCode.Created);
        recovered.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which
            .Should().Be("faulty-reset", "Reset must clear the settings the cached adapter is holding, with no config change to re-key the cache");
    }

    private async Task<System.Text.Json.JsonElement> AddFaultyPartitionAsync(string name, long? capacityBytes = null)
    {
        // Reset first: the control registry is process-wide, and partition creation itself runs a health
        // check and a root EnsureFolder through the very adapter the test is about to break.
        FaultyAdapterControl.Reset(name);
        _faultyPartitions.Add(name);
        return await _factory.AddPartitionAsync(name, "localfs-faulty", capacityBytes);
    }

    /// <summary>The reason GET /v1/rules/evaluate gives for skipping <paramref name="name"/> — the very same
    /// engine call placement itself makes, so it says exactly why an upload would not land there.</summary>
    private static async Task<string> EvaluateRejectionAsync(HttpClient client, string name, long size, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/v1/rules/evaluate?path=/vol/probe.bin&size={size}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.JsonAsync(ct);

        body.GetProperty("candidates").EnumerateArray()
            .Should().NotContain(c => c.GetProperty("partition").GetProperty("name").GetString() == name);

        return body.GetProperty("rejected").EnumerateArray()
            .Single(r => r.GetProperty("partition").GetProperty("name").GetString() == name)
            .GetProperty("reason").GetString()!;
    }

    /// <summary>Faults <paramref name="op"/> and nothing else. A quota failure deliberately does NOT request
    /// an on-demand health check (M2.6.1: a check that then succeeded would clear the capacity shrink within
    /// seconds, and the shrink must hold until the next PERIODIC check), so there is no background check to
    /// race here and no reason to break <see cref="FaultyAdapter.OpHealth"/> as well — the scheduled sweep
    /// runs once at startup, before any of these partitions exist, and then not again for five minutes.</summary>
    private static void Fault(string partitionName, string op) =>
        FaultyAdapterControl.For(partitionName).FaultInjector = (actual, _) =>
            string.Equals(actual, op, StringComparison.Ordinal)
                ? new StorageQuotaExceededException("localfs-faulty", "account is full")
                : null;

    private static async Task<System.Text.Json.JsonElement> GetPartitionAsync(HttpClient client, string name, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }
}

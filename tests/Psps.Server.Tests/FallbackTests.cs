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
        partition.GetProperty("capacityBytes").GetInt64()
            .Should().Be(partition.GetProperty("usedBytes").GetInt64(), "a quota failure shrinks capacity to what is already used");
        partition.GetProperty("reservedBytes").GetInt64().Should().Be(0);
        partition.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeFalse();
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

    private async Task<System.Text.Json.JsonElement> AddFaultyPartitionAsync(string name)
    {
        // Reset first: the control registry is process-wide, and partition creation itself runs a health
        // check and a root EnsureFolder through the very adapter the test is about to break.
        FaultyAdapterControl.Reset(name);
        _faultyPartitions.Add(name);
        return await _factory.AddPartitionAsync(name, "localfs-faulty");
    }

    /// <summary>Faults <paramref name="op"/> AND <see cref="FaultyAdapter.OpHealth"/>: since M2.6, a prepare-
    /// step failure fires an on-demand health check in the background (<c>HealthCheckTrigger</c>), and a
    /// health check that then succeeds would restore the very capacity this test is asserting stays shrunk
    /// (contracts.md "the next health check restores the real figure" — by design, just not the race this
    /// test wants). Failing health too keeps the shrink observable regardless of how that background check
    /// interleaves with the assertions below.</summary>
    private static void Fault(string partitionName, string op) =>
        FaultyAdapterControl.For(partitionName).FaultInjector = (actual, _) =>
            string.Equals(actual, op, StringComparison.Ordinal) || string.Equals(actual, FaultyAdapter.OpHealth, StringComparison.Ordinal)
                ? new StorageQuotaExceededException("localfs-faulty", "account is full")
                : null;

    private static async Task<System.Text.Json.JsonElement> GetPartitionAsync(HttpClient client, string name, CancellationToken ct)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }
}

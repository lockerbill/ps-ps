using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>GET /v1/status</c> (task-6-brief.md "Status"; contracts.md "REST shapes" Status JSON).</summary>
public sealed class StatusTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Status_totals_used_bytes_equals_sum_of_uploads()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var sizes = new[] { 100, 250, 4096 };

        for (var i = 0; i < sizes.Length; i++)
        {
            using var upload = await client.PutContentAsync($"/vol/status-{i}.bin", TestData.RandomBytes(sizes[i]), ct: ct);
            upload.EnsureSuccessStatusCode();
        }

        using var response = await client.GetAsync("/v1/status", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.JsonAsync(ct);
        json.GetProperty("totals").GetProperty("usedBytes").GetInt64().Should().Be(sizes.Sum());
    }

    [Fact]
    public async Task Status_partitions_first_is_local1()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/status", ct);
        var json = await response.JsonAsync(ct);

        json.GetProperty("partitions")[0].GetProperty("name").GetString().Should().Be("local-1");
    }

    [Fact]
    public async Task Status_totals_partitions_count_matches_partition_list()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await _factory.AddLocalFsPartitionAsync("local-2");

        using var response = await client.GetAsync("/v1/status", ct);
        var json = await response.JsonAsync(ct);

        json.GetProperty("totals").GetProperty("partitions").GetInt32().Should().Be(2);
        json.GetProperty("partitions").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Status_totals_sum_capacity_and_free_over_the_partitions_with_a_known_capacity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // Three partitions: two with a capacity override, one (local-1) left as the drive reports it.
        await _factory.AddLocalFsPartitionAsync("local-2");
        await _factory.AddLocalFsPartitionAsync("local-3");
        foreach (var (name, capacity) in new[] { ("local-2", 10_000_000), ("local-3", 20_000_000) })
        {
            using var patch = await client.PatchAsJsonAsync(
                $"/v1/partitions/{name}",
                new { capacityOverrideBytes = capacity, headroomBytes = 1_000_000, headroomPercent = 0 },
                PspsJsonOptions.Web,
                ct);
            patch.EnsureSuccessStatusCode();
        }

        using var response = await client.GetAsync("/v1/status", ct);
        var json = await response.JsonAsync(ct);
        var totals = json.GetProperty("totals");
        var partitions = json.GetProperty("partitions").EnumerateArray().ToList();

        totals.GetProperty("partitions").GetInt32().Should().Be(3);
        totals.GetProperty("capacityBytes").GetInt64()
            .Should().Be(partitions.Sum(p => p.GetProperty("capacityBytes").GetInt64()));
        totals.GetProperty("usedBytes").GetInt64()
            .Should().Be(partitions.Sum(p => p.GetProperty("usedBytes").GetInt64()));
        totals.GetProperty("reservedBytes").GetInt64()
            .Should().Be(partitions.Sum(p => p.GetProperty("reservedBytes").GetInt64()));
        totals.GetProperty("freeBytes").GetInt64()
            .Should().Be(partitions.Sum(p => p.GetProperty("freeBytes").GetInt64()));
        totals.GetProperty("unknownCapacityPartitions").GetInt32().Should().Be(0);

        // Per-partition free is capacity - used - reserved - headroom, the same arithmetic placement uses.
        var local2 = partitions.Single(p => p.GetProperty("name").GetString() == "local-2");
        local2.GetProperty("capacityBytes").GetInt64().Should().Be(10_000_000);
        local2.GetProperty("freeBytes").GetInt64().Should().Be(10_000_000 - 1_000_000);
    }

    [Fact]
    public async Task A_partition_whose_headroom_exceeds_its_capacity_reports_zero_free_not_a_negative()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (var patch = await client.PatchAsJsonAsync(
            "/v1/partitions/local-1",
            new { capacityOverrideBytes = 1000, headroomBytes = 5000 },
            PspsJsonOptions.Web,
            ct))
        {
            patch.EnsureSuccessStatusCode();
        }

        using var response = await client.GetAsync("/v1/status", ct);
        var json = await response.JsonAsync(ct);

        json.GetProperty("partitions")[0].GetProperty("freeBytes").GetInt64().Should().Be(0);
        json.GetProperty("totals").GetProperty("freeBytes").GetInt64().Should().Be(0);
    }
}

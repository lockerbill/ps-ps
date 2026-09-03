using System.Net;
using FluentAssertions;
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
}

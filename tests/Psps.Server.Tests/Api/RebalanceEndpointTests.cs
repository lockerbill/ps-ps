using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/rebalance/plan</c>, <c>GET /v1/rebalance/plans/{id}</c> and
/// <c>POST /v1/rebalance/apply</c> (FS §9, §13) over the real server: admin only, a plan that can be read back
/// until it expires, and <c>rules</c> mode moving exactly the blobs an edited rule re-homes.</summary>
public sealed class RebalanceEndpointTests : IAsyncLifetime
{
    private const long MiB = 1024 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.PartitionCapacityBytes = 64 * MiB;
            options.ExtraConfig["Placement:DefaultHeadroomBytes"] = "0";
        });
        await _factory.AddLocalFsPartitionAsync("local-2", 64 * MiB);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task SeedAsync(HttpClient client, string path, int size, int seed)
    {
        using var response = await client.PutContentAsync(
            path, TestData.RandomBytes(size, seed), request => request.Headers.Add("X-Psps-Partition", "local-1"), Ct);
        response.EnsureSuccessStatusCode();
    }

    private async Task<JsonElement> PlanAsync(HttpClient client, string mode, bool dryRun = false)
    {
        using var response = await client.PostAsJsonAsync("/v1/rebalance/plan", new { mode, dryRun }, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return await response.JsonAsync(Ct);
    }

    private static async Task<string> PartitionIdAsync(HttpClient client, string name)
    {
        using var response = await client.GetAsync($"/v1/partitions/{name}", Ct);
        response.EnsureSuccessStatusCode();
        return (await response.JsonAsync(Ct)).GetProperty("id").GetString()!;
    }

    private async Task PutPhotosRuleAsync(HttpClient client)
    {
        var body = new
        {
            rules = new[]
            {
                new
                {
                    name = "photos-to-local-2",
                    enabled = true,
                    match = new { pathGlob = "/photos/**" },
                    targets = new[] { new { partition = "local-2" } },
                    fallback = "most-free",
                },
            },
        };

        using var response = await client.PutAsJsonAsync("/v1/rules", body, Ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Rules_mode_plans_exactly_the_files_the_edited_rule_re_homes()
    {
        using var client = _factory.CreateClient();
        await SeedAsync(client, "/photos/a.bin", 2048, 101);
        await SeedAsync(client, "/photos/b.bin", 3072, 102);
        await SeedAsync(client, "/docs/c.bin", 1024, 103);

        await PutPhotosRuleAsync(client);

        var plan = await PlanAsync(client, "rules");
        var moves = plan.GetProperty("moves").EnumerateArray().ToList();
        var to = await PartitionIdAsync(client, "local-2");
        var from = await PartitionIdAsync(client, "local-1");

        moves.Should().HaveCount(2, "only the two /photos files match the rule");
        moves.Should().OnlyContain(m => m.GetProperty("to").GetString() == to && m.GetProperty("from").GetString() == from);
        plan.GetProperty("estimatedBytes").GetInt64().Should().Be(2048 + 3072);
        plan.GetProperty("mode").GetString().Should().Be("rules");

        // The plan reads back by id, and applying it moves those two files and nothing else.
        var id = plan.GetProperty("id").GetString()!;
        using (var read = await client.GetAsync($"/v1/rebalance/plans/{id}", Ct))
        {
            read.StatusCode.Should().Be(HttpStatusCode.OK);
            (await read.JsonAsync(Ct)).GetProperty("moves").GetArrayLength().Should().Be(2);
        }

        string jobId;
        using (var apply = await client.PostAsJsonAsync("/v1/rebalance/apply", new { planId = id }, Ct))
        {
            apply.StatusCode.Should().Be(HttpStatusCode.Accepted);
            jobId = (await apply.JsonAsync(Ct)).GetProperty("id").GetString()!;
        }

        var job = await JobsHttp.WaitForTerminalAsync(client, jobId, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "{0}", job.GetProperty("error"));
        job.GetProperty("kind").GetString().Should().Be(JobKinds.Rebalance);
        job.GetProperty("result").GetProperty("moved").GetInt32().Should().Be(2);

        var target = Path.Combine(_factory.PartitionDir("local-2"), "ps-ps", "photos");
        File.Exists(Path.Combine(target, "a.bin")).Should().BeTrue();
        File.Exists(Path.Combine(target, "b.bin")).Should().BeTrue();
        File.Exists(Path.Combine(_factory.PartitionDir("local-2"), "ps-ps", "docs", "c.bin"))
            .Should().BeFalse("nothing but the rule's matches moves");

        // The plan now names the job it became, and cannot be applied twice.
        using (var read = await client.GetAsync($"/v1/rebalance/plans/{id}", Ct))
        {
            (await read.JsonAsync(Ct)).GetProperty("appliedJobId").GetString().Should().Be(jobId);
        }

        using var again = await client.PostAsJsonAsync("/v1/rebalance/apply", new { planId = id }, Ct);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task A_dry_run_is_not_stored()
    {
        using var client = _factory.CreateClient();
        await SeedAsync(client, "/photos/dry.bin", 4096, 110);
        await PutPhotosRuleAsync(client);

        var plan = await PlanAsync(client, "rules", dryRun: true);

        plan.TryGetProperty("id", out var id).Should().BeTrue();
        id.ValueKind.Should().Be(JsonValueKind.Null, "a dry run is computed and thrown away");
        plan.GetProperty("moves").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_unknown_mode_is_a_400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/rebalance/plan", new { mode = "sideways" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("Validation");
    }

    [Fact]
    public async Task An_expired_plan_is_a_404()
    {
        using var client = _factory.CreateClient();

        // Written straight into the index with an expiry in the past: the endpoint must judge a plan by the
        // clock, not by whether the sweep has reached the row.
        var id = "rp_expired";
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var plans = scope.ServiceProvider.GetRequiredService<IRebalancePlanRepository>();
            await plans.AddAsync(
                new RebalancePlan
                {
                    Id = id,
                    Mode = "even",
                    MovesJson = "[]",
                    CreatedAt = DateTimeOffset.UtcNow.AddHours(-3),
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(-2),
                },
                Ct);
        }

        using (var read = await client.GetAsync($"/v1/rebalance/plans/{id}", Ct))
        {
            read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using var apply = await client.PostAsJsonAsync("/v1/rebalance/apply", new { planId = id }, Ct);
        apply.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_read_write_key_may_not_rebalance()
    {
        using var client = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));

        using var plan = await client.PostAsJsonAsync("/v1/rebalance/plan", new { mode = "even" }, Ct);
        plan.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var read = await client.GetAsync("/v1/rebalance/plans/rp_whatever", Ct);
        read.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var apply = await client.PostAsJsonAsync("/v1/rebalance/apply", new { planId = "rp_whatever" }, Ct);
        apply.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

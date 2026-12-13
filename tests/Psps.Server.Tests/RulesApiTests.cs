using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>/v1/rules</c> and <c>/v1/rules/evaluate</c> (task-4-brief.md; FS §5.3, §5.6, §13).</summary>
public sealed class RulesApiTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Get_rules_starts_empty()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/rules", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.JsonAsync(ct);
        json.GetProperty("rules").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Put_then_get_round_trips_ids_and_ordinals()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos-to-drive",
                    enabled = true,
                    match = new { pathPrefix = "/photos/", extensions = new[] { "jpg", "heic" } },
                    targets = new object[] { new { partition = "local-1" } },
                    fallback = "most-free",
                },
                new
                {
                    name = "second",
                    enabled = false,
                    match = new { },
                    targets = new object[] { new { partition = "local-1" } },
                    fallback = "fail",
                },
            },
        };

        using var putResponse = await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct);
        putResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var putJson = await putResponse.JsonAsync(ct);
        var putRules = putJson.GetProperty("rules");
        putRules.GetArrayLength().Should().Be(2);
        putRules[0].GetProperty("ordinal").GetInt32().Should().Be(0);
        putRules[0].GetProperty("id").GetString().Should().StartWith("r_");
        putRules[1].GetProperty("ordinal").GetInt32().Should().Be(1);
        putRules[0].GetProperty("match").GetProperty("extensions")[1].GetString().Should().Be("heic");
        putRules[0].GetProperty("match").GetProperty("minSize").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        putRules[1].GetProperty("fallback").GetString().Should().Be("fail");

        using var getResponse = await client.GetAsync("/v1/rules", ct);
        var getJson = await getResponse.JsonAsync(ct);
        getJson.GetProperty("rules")[0].GetProperty("name").GetString().Should().Be("photos-to-drive");
        getJson.GetProperty("rules")[0].GetProperty("id").GetString().Should().Be(putRules[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Put_with_unknown_target_partition_returns_400_rule_validation_with_problems()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "bad",
                    enabled = true,
                    match = new { },
                    targets = new object[] { new { partition = "does-not-exist" } },
                    fallback = "most-free",
                },
            },
        };

        using var response = await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("RuleValidation");
        envelope.Details.Should().NotBeNull();
        var problems = envelope.Details!.Value.GetProperty("problems");
        problems.GetArrayLength().Should().BeGreaterThan(0);
        problems[0].GetString().Should().Contain("does-not-exist");

        // A failed validation must not have written anything.
        using var getResponse = await client.GetAsync("/v1/rules", ct);
        var getJson = await getResponse.JsonAsync(ct);
        getJson.GetProperty("rules").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Put_with_fallback_fail_and_no_targets_returns_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var body = new { rules = new object[] { new { name = "r", enabled = true, match = new { }, targets = Array.Empty<object>(), fallback = "fail" } } };

        using var response = await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("RuleValidation");
    }

    [Fact]
    public async Task Ro_key_cannot_put_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        var roKey = await _factory.CreateKeyAsync(ApiScope.Ro);
        using var client = _factory.CreateClient(roKey);

        var body = new { rules = Array.Empty<object>() };
        using var response = await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Evaluate_against_three_partitions_returns_matched_rule_and_ordered_candidates()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        // Capacities well above the default 512 MiB headroom (PspsOptions.DefaultHeadroomBytes) so free space
        // stays positive and orders predictably: local-3 (3 GiB) ends up with more free space than local-2
        // (2 GiB), but both are explicit targets so they still precede local-1 (unlimited) in the candidate list.
        await _factory.AddLocalFsPartitionAsync("local-2", capacityBytes: 2L * 1024 * 1024 * 1024);
        await _factory.AddLocalFsPartitionAsync("local-3", capacityBytes: 3L * 1024 * 1024 * 1024);

        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "photos",
                    enabled = true,
                    match = new { pathPrefix = "/photos/" },
                    targets = new object[] { new { partition = "local-2" }, new { partition = "local-3" } },
                    fallback = "most-free",
                },
            },
        };
        using (await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct)) { }

        using var response = await client.GetAsync("/v1/rules/evaluate?path=" + Uri.EscapeDataString("/photos/a.jpg") + "&size=1024", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.JsonAsync(ct);
        json.GetProperty("matchedRule").GetProperty("name").GetString().Should().Be("photos");
        var candidates = json.GetProperty("candidates");
        candidates.GetArrayLength().Should().Be(3);
        candidates[0].GetProperty("partition").GetProperty("name").GetString().Should().Be("local-2");
        candidates[0].GetProperty("freeBytes").GetInt64().Should().BeGreaterThan(0);
        json.GetProperty("rejected").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Evaluate_never_throws_insufficient_storage_even_when_nothing_fits()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        // 1 MiB, smaller than the default 512 MiB headroom, so free is deeply negative for any real size.
        await _factory.AddLocalFsPartitionAsync("local-2", capacityBytes: 1024 * 1024);

        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "too-small",
                    enabled = true,
                    match = new { pathPrefix = "/vol/" },
                    targets = new object[] { new { partition = "local-2" } },
                    fallback = "fail",
                },
            },
        };
        using (await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct)) { }

        using var response = await client.GetAsync(
            "/v1/rules/evaluate?path=" + Uri.EscapeDataString("/vol/huge.bin") + "&size=" + (100L * 1024 * 1024),
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        json.GetProperty("matchedRule").GetProperty("name").GetString().Should().Be("too-small");
        json.GetProperty("candidates").GetArrayLength().Should().Be(0);
        json.GetProperty("rejected").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Evaluate_with_unknown_size_skips_size_rules()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var body = new
        {
            rules = new object[]
            {
                new
                {
                    name = "big-only",
                    enabled = true,
                    match = new { minSize = 1024L * 1024 * 1024 },
                    targets = Array.Empty<object>(),
                    fallback = "most-free",
                },
            },
        };
        using (await client.PutAsJsonAsync("/v1/rules", body, PspsJsonOptions.Web, ct)) { }

        // No size query param: unknown size, so "big-only" (minSize set) must not match — the default applies.
        using var response = await client.GetAsync("/v1/rules/evaluate?path=" + Uri.EscapeDataString("/vol/x.bin"), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        json.GetProperty("matchedRule").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
    }

    [Fact]
    public async Task Evaluate_with_invalid_path_returns_400()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/rules/evaluate?path=" + Uri.EscapeDataString("relative/path"), ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}

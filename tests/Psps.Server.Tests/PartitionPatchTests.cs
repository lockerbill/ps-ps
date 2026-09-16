using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>PATCH /v1/partitions/{id}</c> and <c>POST /v1/partitions/{id}/health</c> (task-5-brief.md;
/// FS §4.1–4.3, §13): every patchable field, the states a user may not set, and what a state change actually
/// does to placement and to reads.</summary>
public sealed class PartitionPatchTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<JsonElement> PatchAsync(HttpClient client, string idOrName, object body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.PatchAsJsonAsync(
            $"/v1/partitions/{idOrName}",
            body,
            PspsJsonOptions.Web,
            TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(expected);
        return await response.JsonAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Patch_renames_a_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var patched = await PatchAsync(client, "local-1", new { name = "renamed-1" });
        patched.GetProperty("name").GetString().Should().Be("renamed-1");

        using var byNewName = await client.GetAsync("/v1/partitions/renamed-1", ct);
        byNewName.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Patch_to_an_existing_name_returns_409()
    {
        var ct = TestContext.Current.CancellationToken;
        await _factory.AddLocalFsPartitionAsync("local-2");
        using var client = _factory.CreateClient();

        using var response = await client.PatchAsJsonAsync("/v1/partitions/local-1", new { name = "local-2" }, PspsJsonOptions.Web, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("AlreadyExists");
    }

    [Fact]
    public async Task Patch_sets_priority_tags_and_headroom()
    {
        using var client = _factory.CreateClient();

        var patched = await PatchAsync(client, "local-1", new
        {
            priority = 7,
            tags = new[] { "fast", "tier-1" },
            headroomBytes = 4096,
            headroomPercent = 1.5,
        });

        patched.GetProperty("priority").GetInt32().Should().Be(7);
        patched.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Should().Equal("fast", "tier-1");
        patched.GetProperty("headroomBytes").GetInt64().Should().Be(4096);
        patched.GetProperty("headroomPercent").GetDouble().Should().Be(1.5);
    }

    [Fact]
    public async Task Patch_leaves_unmentioned_fields_alone()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await PatchAsync(client, "local-1", new { priority = 3, tags = new[] { "keep" } });

        await PatchAsync(client, "local-1", new { headroomBytes = 99 });

        using var response = await client.GetAsync("/v1/partitions/local-1", ct);
        var json = await response.JsonAsync(ct);
        json.GetProperty("priority").GetInt32().Should().Be(3);
        json.GetProperty("tags").EnumerateArray().Select(t => t.GetString()).Should().Equal("keep");
    }

    /// <summary><c>draining</c> joined the settable states in M8 (FS §4.2) and has a test of its own in
    /// <c>Acceptance/Scenario7DrainTests</c>; <c>unreachable</c> is still health-check territory only.</summary>
    [Theory]
    [InlineData("unreachable")]
    [InlineData("sideways")]
    public async Task Patch_refuses_states_a_user_may_not_set(string state)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PatchAsJsonAsync("/v1/partitions/local-1", new { state }, PspsJsonOptions.Web, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Theory]
    [InlineData("{\"headroomBytes\":-1}")]
    [InlineData("{\"headroomPercent\":60}")]
    [InlineData("{\"capacityOverrideBytes\":-5}")]
    [InlineData("{\"tags\":[\"Bad Tag\"]}")]
    [InlineData("{\"name\":\"\"}")]
    [InlineData("{\"priority\":\"high\"}")]
    public async Task Patch_refuses_invalid_values(string body)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using var content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.PatchAsync("/v1/partitions/local-1", content, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Patch_ignores_unknown_fields()
    {
        using var client = _factory.CreateClient();

        var patched = await PatchAsync(client, "local-1", new { priority = 2, somethingElse = "ignored" });

        patched.GetProperty("priority").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Readonly_partition_is_skipped_by_placement_but_still_readable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(64);

        // A file already on local-1, before it goes read-only.
        using (var seeded = await client.PutContentAsync("/vol/on-readonly.bin", payload, ct: ct))
        {
            seeded.StatusCode.Should().Be(HttpStatusCode.Created);
            seeded.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");
        }

        await _factory.AddLocalFsPartitionAsync("local-2");
        await PatchAsync(client, "local-1", new { state = "readonly" });

        // New uploads go elsewhere... (a different payload: identical bytes would be a dedup hit, which
        // never reaches placement at all and would report the EXISTING blob's partition)
        using (var upload = await client.PutContentAsync("/vol/after-readonly.bin", TestData.RandomBytes(64, seed: 4711), ct: ct))
        {
            upload.StatusCode.Should().Be(HttpStatusCode.Created);
            upload.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-2");
        }

        // ...while what is already there stays readable (FS §4.2: "reads only").
        (await client.GetBytesAsync("/vol/on-readonly.bin", ct)).Should().Equal(payload);
    }

    [Fact]
    public async Task Disabled_partition_refuses_downloads_with_503_partition_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/on-disabled.bin", TestData.RandomBytes(32), ct: ct)) { }

        await PatchAsync(client, "local-1", new { state = "disabled" });

        using var response = await client.GetAsync(HttpExtensions.ContentUri("/vol/on-disabled.bin"), ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("PartitionUnavailable");
    }

    [Fact]
    public async Task Headroom_change_is_visible_in_rules_evaluate_free_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await PatchAsync(client, "local-1", new { headroomBytes = 0, headroomPercent = 0, capacityOverrideBytes = 10_000_000 });

        using var before = await client.GetAsync("/v1/rules/evaluate?path=%2Fvol%2Fx.bin", ct);
        var freeBefore = (await before.JsonAsync(ct)).GetProperty("candidates")[0].GetProperty("freeBytes").GetInt64();

        await PatchAsync(client, "local-1", new { headroomBytes = 1_000_000 });

        using var after = await client.GetAsync("/v1/rules/evaluate?path=%2Fvol%2Fx.bin", ct);
        var freeAfter = (await after.JsonAsync(ct)).GetProperty("candidates")[0].GetProperty("freeBytes").GetInt64();

        freeAfter.Should().Be(freeBefore - 1_000_000);
    }

    [Fact]
    public async Task Capacity_override_can_be_set_and_cleared()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var set = await PatchAsync(client, "local-1", new { capacityOverrideBytes = 5_000_000 });
        set.GetProperty("capacityOverrideBytes").GetInt64().Should().Be(5_000_000);

        using (var status = await client.GetAsync("/v1/status", ct))
        {
            (await status.JsonAsync(ct)).GetProperty("partitions")[0].GetProperty("capacityBytes").GetInt64()
                .Should().Be(5_000_000, "status reports override ?? provider capacity");
        }

        // A patch that does not mention the field must not clear it.
        var untouched = await PatchAsync(client, "local-1", new { priority = 1 });
        untouched.GetProperty("capacityOverrideBytes").GetInt64().Should().Be(5_000_000);

        using var response = await client.PatchAsync(
            "/v1/partitions/local-1",
            new StringContent("{\"capacityOverrideBytes\":null}", System.Text.Encoding.UTF8, "application/json"),
            ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.JsonAsync(ct)).GetProperty("capacityOverrideBytes").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Patch_requires_admin_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var rwToken = await _factory.CreateKeyAsync(Psps.Core.Domain.ApiScope.Rw);
        using var client = _factory.CreateClient(rwToken);

        using var response = await client.PatchAsJsonAsync("/v1/partitions/local-1", new { priority = 1 }, PspsJsonOptions.Web, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Patch_of_an_unknown_partition_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PatchAsJsonAsync("/v1/partitions/nope", new { priority = 1 }, PspsJsonOptions.Web, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Health_check_refreshes_the_partition_and_reports_ok()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/v1/partitions/local-1/health", null, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        json.GetProperty("health").GetProperty("ok").GetBoolean().Should().BeTrue();
        json.GetProperty("health").GetProperty("checkedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task Health_check_of_an_unknown_partition_returns_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsync("/v1/partitions/nope/health", null, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>GET/PATCH /v1/config</c> (task-5-brief.md; FS §13, §18; DS §12): effective values and their
/// source, validation, persistence across a restart, and — the point of the whole mechanism — that a change
/// reaches the running services through <c>IOptionsMonitor</c> without a restart.</summary>
public sealed class ConfigApiTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private async Task<JsonElement> GetConfigAsync(HttpClient client)
    {
        var ct = TestContext.Current.CancellationToken;
        using var response = await client.GetAsync("/v1/config", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    private static async Task<JsonElement> PatchConfigAsync(HttpClient client, string json, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var ct = TestContext.Current.CancellationToken;
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await client.PatchAsync("/v1/config", content, ct);
        response.StatusCode.Should().Be(expected);
        return await response.JsonAsync(ct);
    }

    [Fact]
    public async Task Get_config_lists_every_tunable_with_its_default()
    {
        using var client = _factory.CreateClient();

        var config = await GetConfigAsync(client);

        config.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("30.00:00:00");
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("default");
        config.GetProperty("dedup.mode").GetProperty("value").GetString().Should().Be("reference");
        config.GetProperty("jobs.maxConcurrent").GetProperty("value").GetInt32().Should().Be(4);
        config.EnumerateObject().Should().HaveCount(Psps.Core.Options.SettingsCatalog.All.Count);
    }

    [Fact]
    public async Task Get_config_requires_admin_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var roToken = await _factory.CreateKeyAsync(Psps.Core.Domain.ApiScope.Ro);
        using var client = _factory.CreateClient(roToken);

        using var response = await client.GetAsync("/v1/config", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Patch_stores_an_override_and_reports_it_as_a_setting()
    {
        using var client = _factory.CreateClient();

        var patched = await PatchConfigAsync(client, """{"trash.retention":"P7D"}""");

        patched.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("7.00:00:00");
        patched.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("setting");

        var config = await GetConfigAsync(client);
        config.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("7.00:00:00");
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("setting");
    }

    [Fact]
    public async Task An_override_survives_a_restart()
    {
        using (var client = _factory.CreateClient())
        {
            await PatchConfigAsync(client, """{"trash.retention":"P7D","jobs.maxConcurrent":16}""");
        }

        await _factory.RestartAsync();

        using var afterRestart = _factory.CreateClient();
        var config = await GetConfigAsync(afterRestart);
        config.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("7.00:00:00");
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("setting");
        config.GetProperty("jobs.maxConcurrent").GetProperty("value").GetInt32().Should().Be(16);
    }

    [Fact]
    public async Task Patch_with_null_removes_the_override()
    {
        using var client = _factory.CreateClient();
        await PatchConfigAsync(client, """{"trash.retention":"P7D"}""");

        var cleared = await PatchConfigAsync(client, """{"trash.retention":null}""");

        cleared.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("30.00:00:00");
        cleared.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("default");
    }

    [Theory]
    [InlineData("""{"nope":"1"}""")]
    [InlineData("""{"server.listen":"http://0.0.0.0:9"}""")]
    [InlineData("""{"trash.retention":"yesterday"}""")]
    [InlineData("""{"jobs.maxConcurrent":0}""")]
    [InlineData("""{"placement.defaultHeadroomPercent":80}""")]
    public async Task Patch_refuses_unknown_keys_and_bad_values_with_problems(string body)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PatchAsync("/v1/config", content, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Details!.Value.GetProperty("problems").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task A_rejected_patch_writes_nothing_at_all()
    {
        using var client = _factory.CreateClient();

        // One good key and one bad one: the good one must not be applied either.
        await PatchConfigAsync(client, """{"trash.retention":"P7D","jobs.maxConcurrent":0}""", HttpStatusCode.BadRequest);

        var config = await GetConfigAsync(client);
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("default");
    }

    [Fact]
    public async Task Patch_requires_admin_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var rwToken = await _factory.CreateKeyAsync(Psps.Core.Domain.ApiScope.Rw);
        using var client = _factory.CreateClient(rwToken);
        using var content = new StringContent("""{"trash.retention":"P7D"}""", Encoding.UTF8, "application/json");

        using var response = await client.PatchAsync("/v1/config", content, ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_value_from_appsettings_json_reports_source_file()
    {
        // Written into the data directory the server reads its appsettings.json from, then picked up on the
        // next start (the JSON source is deliberately not reload-watched — PspsServer.ConfigureConfiguration).
        await File.WriteAllTextAsync(
            Path.Combine(_factory.DataDir, "appsettings.json"),
            """{"Trash":{"Retention":"3.00:00:00"}}""",
            TestContext.Current.CancellationToken);
        await _factory.RestartAsync();

        using var client = _factory.CreateClient();
        var config = await GetConfigAsync(client);

        config.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("3.00:00:00");
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("file");
    }

    [Fact]
    public async Task A_setting_row_beats_appsettings_json()
    {
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(
            Path.Combine(_factory.DataDir, "appsettings.json"),
            """{"Trash":{"Retention":"3.00:00:00"}}""",
            ct);
        await _factory.RestartAsync();

        using var client = _factory.CreateClient();
        await PatchConfigAsync(client, """{"trash.retention":"P7D"}""");

        var config = await GetConfigAsync(client);
        config.GetProperty("trash.retention").GetProperty("value").GetString().Should().Be("7.00:00:00");
        config.GetProperty("trash.retention").GetProperty("source").GetString().Should().Be("setting");
    }

    [Fact]
    public async Task A_changed_placement_default_reaches_a_service_without_a_restart()
    {
        // The whole point of the settings table: IOptionsMonitor re-binds PspsOptions when the provider
        // reloads, so PartitionService reads the NEW default headroom when it creates the next partition.
        // Headroom is per-partition once created, so an existing partition is deliberately unaffected.
        using var client = _factory.CreateClient();
        var before = await _factory.AddLocalFsPartitionAsync("before-change");
        before.GetProperty("headroomBytes").GetInt64().Should().Be(512L * 1024 * 1024);

        await PatchConfigAsync(client, """{"placement.defaultHeadroomBytes":"1MiB","placement.defaultHeadroomPercent":0}""");

        var after = await _factory.AddLocalFsPartitionAsync("after-change");
        after.GetProperty("headroomBytes").GetInt64().Should().Be(1024 * 1024);
        after.GetProperty("headroomPercent").GetDouble().Should().Be(0);

        using var unchanged = await client.GetAsync("/v1/partitions/before-change", TestContext.Current.CancellationToken);
        (await unchanged.JsonAsync(TestContext.Current.CancellationToken))
            .GetProperty("headroomBytes").GetInt64().Should().Be(512L * 1024 * 1024);
    }

    [Fact]
    public async Task Sizes_and_durations_are_stored_canonically()
    {
        using var client = _factory.CreateClient();

        var patched = await PatchConfigAsync(client, """{"upload.partBufferBytes":"512MiB","health.interval":"PT30S"}""");

        patched.GetProperty("upload.partBufferBytes").GetProperty("value").GetInt64().Should().Be(536_870_912);
        patched.GetProperty("health.interval").GetProperty("value").GetString().Should().Be("00:00:30");
    }
}

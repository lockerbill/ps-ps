using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>/v1/partitions</c> CRUD and placement (task-6-brief.md "Partitions"; FS §4, §13).</summary>
public sealed class PartitionsApiTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task List_partitions_shows_local1_active_with_config_path()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/v1/partitions", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await response.JsonAsync(ct);
        var local1 = json.EnumerateArray().First(p => p.GetProperty("name").GetString() == "local-1");
        local1.GetProperty("provider").GetString().Should().Be("localfs");
        local1.GetProperty("state").GetString().Should().Be("active");
        local1.GetProperty("config").GetProperty("path").GetString().Should().Be(_factory.PartitionDir("local-1"));
    }

    [Fact]
    public async Task Get_partition_by_name_and_by_id()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var byName = await client.GetAsync("/v1/partitions/local-1", ct);
        byName.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await byName.JsonAsync(ct);
        var id = json.GetProperty("id").GetString()!;

        using var byId = await client.GetAsync($"/v1/partitions/{id}", ct);
        byId.StatusCode.Should().Be(HttpStatusCode.OK);
        var jsonById = await byId.JsonAsync(ct);
        jsonById.GetProperty("name").GetString().Should().Be("local-1");
    }

    [Fact]
    public async Task Post_partition_with_unsupported_provider_returns_400_validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client
            .PostAsJsonAsync("/v1/partitions", new { name = "od-partition", provider = "onedrive", config = new { } }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
    }

    [Theory]
    [InlineData("some/relative/dir")]
    [InlineData("C:foo")]
    public async Task Post_localfs_partition_with_a_relative_path_returns_400_validation(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // A path that is not fully qualified resolves against whatever working directory the server process
        // happens to have, so it is refused at add time (M1 final-review residual (c)) rather than silently
        // pointing somewhere different on the next start. "C:foo" is the drive-relative form that
        // Path.IsPathRooted would have let through on Windows.
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "relative-1", provider = "localfs", config = new { path } },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("absolute");
    }

    [Fact]
    public async Task Post_partition_duplicate_name_returns_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "local-1", provider = "localfs", config = new { path = Path.Combine(_factory.DataDir, "dup") } },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("AlreadyExists");
    }

    [Fact]
    public async Task Delete_partition_holding_blob_returns_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/holds-blob.bin", TestData.RandomBytes(8), ct: ct)) { }

        using var getPartition = await client.GetAsync("/v1/partitions/local-1", ct);
        var id = (await getPartition.JsonAsync(ct)).GetProperty("id").GetString();

        using var response = await client.DeleteAsync($"/v1/partitions/{id}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Conflict");
    }

    [Fact]
    public async Task Delete_partition_force_true_returns_204_and_file_then_404()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        using (await client.PutContentAsync("/vol/force-delete.bin", TestData.RandomBytes(8), ct: ct)) { }

        using var getPartition = await client.GetAsync("/v1/partitions/local-1", ct);
        var id = (await getPartition.JsonAsync(ct)).GetProperty("id").GetString();

        using var deleteResponse = await client.DeleteAsync($"/v1/partitions/{id}?force=true", ct);
        deleteResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var statResponse = await client.GetAsync(HttpExtensions.StatUri("/vol/force-delete.bin"), ct);
        statResponse.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Insufficient_capacity_partition_returns_507_with_rejected_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await _factory.AddLocalFsPartitionAsync("local-2", capacityBytes: 1024 * 1024);

        using var response = await client.PutContentAsync(
            "/vol/too-big.bin",
            TestData.RandomBytes(2 * 1024 * 1024),
            req => req.Headers.Add("X-Psps-Partition", "local-2"),
            ct);

        response.StatusCode.Should().Be((HttpStatusCode)507);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("InsufficientStorage");
        envelope.Details.Should().NotBeNull();
        envelope.Details!.Value.GetProperty("rejected")[0].GetProperty("partition").GetString().Should().Be("local-2");
    }

    [Fact]
    public async Task Put_with_partition_override_header_places_file_on_named_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        await _factory.AddLocalFsPartitionAsync("local-2");
        var payload = TestData.RandomBytes(256);

        using var response = await client.PutContentAsync(
            "/vol/on-local-2.bin",
            payload,
            req => req.Headers.Add("X-Psps-Partition", "local-2"),
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        response.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-2");

        var osPath = Path.Combine(_factory.PartitionDir("local-2"), "ps-ps", "vol", "on-local-2.bin");
        File.ReadAllBytes(osPath).Should().Equal(payload);
    }
}

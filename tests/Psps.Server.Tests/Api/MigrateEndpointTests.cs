using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/files/migrate</c> (FS §9, §13): admin only, answered <c>202</c> with the job that does
/// the moving. When it finishes the file is on the other partition — same path, same bytes, and the object
/// really has moved on the two providers.</summary>
public sealed class MigrateEndpointTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        await _factory.AddLocalFsPartitionAsync("local-2");
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<HttpResponseMessage> MigrateAsync(HttpClient client, string path, string toPartition) =>
        client.PostAsJsonAsync("/v1/files/migrate", new { path, toPartition }, Ct);

    private static async Task SeedOnLocal1Async(HttpClient client, string path, byte[] payload)
    {
        using var response = await client.PutContentAsync(
            path, payload, request => request.Headers.Add("X-Psps-Partition", "local-1"), Ct);
        response.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_migrate_moves_the_object_between_the_two_providers_and_the_path_never_changes()
    {
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(4096, seed: 41);
        await SeedOnLocal1Async(client, "/vol/migrate-me.bin", payload);

        using var response = await MigrateAsync(client, "/vol/migrate-me.bin", "local-2");
        await JobsHttp.AwaitSuccessAsync(client, response, JobKinds.Migrate, Ct);

        using var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/migrate-me.bin"), Ct);
        stat.StatusCode.Should().Be(HttpStatusCode.OK);
        (await stat.JsonAsync(Ct)).GetProperty("partition").GetProperty("name").GetString().Should().Be("local-2");

        (await client.GetBytesAsync("/vol/migrate-me.bin", Ct)).Should().Equal(payload);

        var onOne = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", "vol", "migrate-me.bin");
        var onTwo = Path.Combine(_factory.PartitionDir("local-2"), "ps-ps", "vol", "migrate-me.bin");
        File.Exists(onOne).Should().BeFalse("the source is deleted once the index has committed the target");
        File.ReadAllBytes(onTwo).Should().Equal(payload);
    }

    [Fact]
    public async Task The_accepted_response_carries_the_job_and_its_location()
    {
        using var client = _factory.CreateClient();
        await SeedOnLocal1Async(client, "/vol/migrate-accepted.bin", TestData.RandomBytes(64, seed: 42));

        using var response = await MigrateAsync(client, "/vol/migrate-accepted.bin", "local-2");

        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.Migrate, Ct);
        await JobsHttp.WaitForTerminalAsync(client, id, Ct);
    }

    [Fact]
    public async Task Migrate_needs_an_admin_key()
    {
        using var client = _factory.CreateClient();
        await SeedOnLocal1Async(client, "/vol/migrate-forbidden.bin", TestData.RandomBytes(64, seed: 43));

        using var rwClient = _factory.CreateClient(await _factory.CreateKeyAsync(ApiScope.Rw));
        using var response = await MigrateAsync(rwClient, "/vol/migrate-forbidden.bin", "local-2");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_unknown_path_is_a_404()
    {
        using var client = _factory.CreateClient();

        using var response = await MigrateAsync(client, "/vol/not-here.bin", "local-2");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("NotFound");
    }

    [Fact]
    public async Task An_unknown_partition_is_a_404()
    {
        using var client = _factory.CreateClient();
        await SeedOnLocal1Async(client, "/vol/migrate-nowhere.bin", TestData.RandomBytes(64, seed: 44));

        using var response = await MigrateAsync(client, "/vol/migrate-nowhere.bin", "local-9");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_folder_is_a_400()
    {
        using var client = _factory.CreateClient();
        await SeedOnLocal1Async(client, "/vol/migrate-dir/a.bin", TestData.RandomBytes(64, seed: 45));

        using var response = await MigrateAsync(client, "/vol/migrate-dir", "local-2");

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task A_missing_body_field_is_a_400()
    {
        using var client = _factory.CreateClient();

        using var response = await client.PostAsJsonAsync("/v1/files/migrate", new { path = "/vol/x.bin" }, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("Validation");
    }
}

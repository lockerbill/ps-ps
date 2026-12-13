using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.S3;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary><c>/v1/partitions</c> CRUD and placement (task-6-brief.md "Partitions"; FS §4, §13), plus the
/// S3 provider's add-time behaviour (M4 task 5). The class joins the "minio" collection so the one fact that
/// needs a real bucket can share the suite's single MinIO container; every other fact ignores it.</summary>
[Collection("minio")]
public sealed class PartitionsApiTests(MinioFixture minio) : IAsyncLifetime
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

    /// <summary>An M10 provider given an empty config is refused as a validation failure of THAT provider's
    /// schema. A kind with no factory would answer 400 too, but as "Unknown provider" — so asserting the
    /// message is not that is what proves <c>PspsServer</c> registers both factories.</summary>
    [Theory]
    [InlineData("onedrive", "od-partition")]
    [InlineData("dropbox", "dbx-partition")]
    public async Task Post_partition_of_a_known_provider_with_an_empty_config_returns_400_validation(string provider, string name)
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using var response = await client
            .PostAsJsonAsync("/v1/partitions", new { name, provider, config = new { } }, ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().NotContain("Unknown provider").And.Contain("refreshToken");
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

    [Fact]
    public async Task Post_s3_partition_with_a_bad_bucket_name_returns_400_naming_the_field()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // Upper case and an underscore: rejected by S3AdapterFactory.ValidateConfig before any adapter is
        // built, so the answer names the field instead of surfacing as a failed pre-flight against a
        // bucket that could never have existed.
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new
            {
                name = "s3-bad-bucket",
                provider = "s3",
                config = new
                {
                    endpoint = "https://s3.example.invalid",
                    bucket = "Not_A_Bucket",
                    accessKeyId = "AKIA",
                    secretAccessKey = "shhh",
                    capacityBytes = 1L << 30,
                },
            },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Validation");
        envelope.Message.Should().Contain("'bucket'");
        envelope.Message.Should().NotContain("shhh");
    }

    [Fact]
    public async Task Post_s3_partition_with_unreachable_endpoint_returns_503()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // Port 1 refuses the connection immediately: the config is valid, so the request gets as far as
        // PartitionService.AddAsync's pre-flight CheckHealthAsync, which fails and becomes a
        // PartitionUnavailableException — 503, not a 400.
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new
            {
                name = "s3-unreachable",
                provider = "s3",
                config = new
                {
                    endpoint = "http://127.0.0.1:1",
                    bucket = "psps-test",
                    accessKeyId = "AKIA",
                    secretAccessKey = "shhh",
                    capacityBytes = 1L << 30,
                },
            },
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("PartitionUnavailable");
        envelope.Message.Should().NotContain("shhh");
    }

    /// <summary>Ruling (ii): a bucket that does not exist is a real endpoint answering <c>NoSuchBucket</c>,
    /// not a dead socket — so the add's pre-flight health check has to say what is actually wrong. The
    /// missing bucket is deliberately kept out of the breaker, which is what keeps this answer specific
    /// instead of a generic "the provider circuit is open" once a few probes have gone by.</summary>
    [Fact]
    public async Task Post_s3_partition_against_a_bucket_that_does_not_exist_returns_503_naming_the_bucket()
    {
        if (minio.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var ct = TestContext.Current.CancellationToken;
        var config = minio.Config(10L << 30);
        config["bucket"] = "psps-no-such-bucket";

        using var client = _factory.CreateClient();
        using var response = await client.PostAsJsonAsync(
            "/v1/partitions",
            new { name = "s3-missing-bucket", provider = "s3", config },
            PspsJsonOptions.Web,
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("PartitionUnavailable");
        envelope.Message.Should().Contain("bucket", "the operator has to be told what to fix");
        envelope.Message.Should().NotContain(config["secretAccessKey"]!.GetValue<string>());
    }

    [Fact]
    public async Task Get_s3_partition_redacts_both_secret_fields()
    {
        if (minio.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }

        var ct = TestContext.Current.CancellationToken;
        JsonObject config = minio.Config(10L << 30);
        var created = await _factory.AddS3PartitionAsync("s3-redact", config);

        created.GetProperty("provider").GetString().Should().Be("s3");
        created.GetProperty("config").GetProperty("accessKeyId").GetString().Should().Be("***");
        created.GetProperty("config").GetProperty("secretAccessKey").GetString().Should().Be("***");

        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/partitions/s3-redact", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        // Read the raw body once and parse it here, so the same bytes back both the field assertions and
        // the "no secret anywhere in the payload" assertion.
        var body = await response.Content.ReadAsStringAsync(ct);
        using var document = JsonDocument.Parse(body);
        var fetched = document.RootElement.GetProperty("config");
        fetched.GetProperty("accessKeyId").GetString().Should().Be("***");
        fetched.GetProperty("secretAccessKey").GetString().Should().Be("***");
        fetched.GetProperty("bucket").GetString().Should().Be(MinioFixture.Bucket);

        body.Should().NotContain(config["secretAccessKey"]!.GetValue<string>());
        body.Should().NotContain(config["accessKeyId"]!.GetValue<string>());
    }
}

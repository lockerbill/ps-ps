using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.S3;
using Psps.Cli;
using Psps.Core.Ids;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition add s3</c> (FS §17, plan "CLI"): the flags, the
/// <c>PSPS_S3_SECRET_KEY</c> fallback that keeps the secret out of shell history, and the round trip through
/// a real server against MinIO. The two usage-error facts need no Docker; the rest skip when the MinIO
/// fixture could not start.</summary>
[Collection("minio")]
public sealed class PartitionAddS3Tests(MinioFixture fixture) : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Add_s3_without_capacity_is_a_usage_error()
    {
        var result = await _cli.RunAsync(
            "partition", "add", "s3",
            "--name", "s3-nocap",
            "--endpoint", "https://s3.example.invalid",
            "--bucket", "psps-test",
            "--access-key", "AKIA",
            "--secret-key", "shhh");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("--capacity");
        result.Err.Should().NotContain("shhh", "the CLI never echoes the secret key");
    }

    [Fact]
    public async Task Add_s3_without_a_secret_key_or_the_env_var_is_a_usage_error()
    {
        var result = await _cli.RunAsync(
            "partition", "add", "s3",
            "--name", "s3-nosecret",
            "--endpoint", "https://s3.example.invalid",
            "--bucket", "psps-test",
            "--access-key", "AKIA",
            "--capacity", "10GiB");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("--secret-key or PSPS_S3_SECRET_KEY is required");
    }

    [Fact]
    public async Task Add_s3_creates_the_partition_and_show_redacts_both_secrets()
    {
        SkipWithoutMinio();
        var name = "s3-" + Ulid.NewString().ToLowerInvariant()[..8];

        var add = await _cli.RunAsync(
            "partition", "add", "s3",
            "--name", name,
            "--endpoint", fixture.Endpoint,
            "--bucket", MinioFixture.Bucket,
            "--access-key", fixture.AccessKey,
            "--secret-key", fixture.SecretKey,
            "--capacity", "10GiB",
            "--region", "us-east-1",
            "--path-style", "true");

        add.Exit.Should().Be(ExitCodes.Ok, add.Err);
        add.Out.Should().Contain(name);
        add.Out.Should().NotContain(fixture.SecretKey);

        var list = await _cli.RunAsync("partition", "list");
        list.Exit.Should().Be(ExitCodes.Ok);
        list.Out.Should().Contain(name);
        list.Out.Should().Contain("s3");

        var show = await _cli.RunAsync("partition", "show", name);
        show.Exit.Should().Be(ExitCodes.Ok);
        show.Out.Should().Contain("provider: s3");
        show.Out.Should().Contain("\"accessKeyId\":\"***\"");
        show.Out.Should().Contain("\"secretAccessKey\":\"***\"");
        show.Out.Should().NotContain(fixture.SecretKey);
        show.Out.Should().NotContain(fixture.AccessKey);
    }

    [Fact]
    public async Task Add_s3_reads_the_secret_key_from_PSPS_S3_SECRET_KEY()
    {
        SkipWithoutMinio();
        var name = "s3env-" + Ulid.NewString().ToLowerInvariant()[..8];
        _cli.EnvironmentVariables["PSPS_S3_SECRET_KEY"] = fixture.SecretKey;

        var add = await _cli.RunAsync(
            "partition", "add", "s3",
            "--name", name,
            "--endpoint", fixture.Endpoint,
            "--bucket", MinioFixture.Bucket,
            "--access-key", fixture.AccessKey,
            "--capacity", "10GiB");

        add.Exit.Should().Be(ExitCodes.Ok, add.Err);

        var show = await _cli.RunAsync("partition", "show", name);
        show.Exit.Should().Be(ExitCodes.Ok);
        show.Out.Should().Contain("provider: s3");
        show.Out.Should().Contain("\"secretAccessKey\":\"***\"");
    }

    [Fact]
    public async Task Add_s3_with_path_style_false_posts_forcePathStyle_false()
    {
        // AWS S3 is the endpoint that wants virtual-host addressing, and no MinIO container can stand in
        // for it (path-style is exactly what MinIO needs), so the fact is proved where it actually lives:
        // in the request body the CLI builds. Everything downstream of that is the server's business and is
        // covered by the MinIO round trip above.
        using var handler = new CapturingHandler();
        using var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://test/") };
        var cli = new CliRunner((_, _) => httpClient);

        var result = await cli.RunAsync(
            "partition", "add", "s3",
            "--name", "aws-1",
            "--endpoint", "https://s3.eu-central-1.amazonaws.com",
            "--region", "eu-central-1",
            "--bucket", "my-bucket",
            "--access-key", "AKIA",
            "--secret-key", "shhh",
            "--capacity", "500GiB",
            "--path-style", "false");

        result.Exit.Should().Be(ExitCodes.Ok, result.Err);

        var posted = JsonNode.Parse(handler.Body!)!.AsObject();
        posted["provider"]!.GetValue<string>().Should().Be("s3");

        var config = posted["config"]!.AsObject();
        config["forcePathStyle"]!.GetValue<bool>().Should().BeFalse();
        config["region"]!.GetValue<string>().Should().Be("eu-central-1");
        config["capacityBytes"]!.GetValue<long>().Should().Be(500L << 30);
    }

    private void SkipWithoutMinio()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }
    }

    /// <summary>Keeps the body of the one request it is sent and answers with a minimal, valid
    /// <c>PartitionJson</c>, so a test can assert on exactly what the CLI put on the wire.</summary>
    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

            const string partition = """
                {"id":"p_01TEST","name":"aws-1","provider":"s3","root":"ps-ps","state":"active",
                 "capacityBytes":536870912000,"capacityOverrideBytes":536870912000,"capacityShrunkBytes":null,
                 "usedBytes":0,"reservedBytes":0,"providerUsedBytes":null,"headroomBytes":0,"headroomPercent":0,
                 "priority":0,"tags":[],"config":{"accessKeyId":"***","secretAccessKey":"***"},
                 "health":{"ok":true,"checkedAt":null,"error":null,"authFailure":false},"drained":false,
                 "createdAt":"2026-09-07T00:00:00+00:00","updatedAt":"2026-09-07T00:00:00+00:00"}
                """;

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent(partition, Encoding.UTF8, "application/json"),
            };
        }
    }
}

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

    private void SkipWithoutMinio()
    {
        if (fixture.SkipReason is { } reason)
        {
            Assert.Skip(reason);
        }
    }
}

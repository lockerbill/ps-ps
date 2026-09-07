using System.Net;
using System.Text.Json.Nodes;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>Pure config parsing and validation — no bucket, no Docker.</summary>
public sealed class S3ConfigTests
{
    private static JsonObject Valid() => new()
    {
        ["endpoint"] = "https://s3.example.com",
        ["region"] = "eu-central-1",
        ["bucket"] = "psps-test",
        ["accessKeyId"] = "AKIAEXAMPLE",
        ["secretAccessKey"] = "s3cret",
        ["forcePathStyle"] = true,
        ["capacityBytes"] = 10L << 30,
        ["storageClass"] = "STANDARD",
    };

    [Fact]
    public void Parse_reads_every_field()
    {
        var config = S3Config.Parse(Valid());

        config.Endpoint.Should().Be("https://s3.example.com");
        config.Region.Should().Be("eu-central-1");
        config.Bucket.Should().Be("psps-test");
        config.AccessKeyId.Should().Be("AKIAEXAMPLE");
        config.SecretAccessKey.Should().Be("s3cret");
        config.ForcePathStyle.Should().BeTrue();
        config.CapacityBytes.Should().Be(10L << 30);
        config.StorageClass.Should().Be("STANDARD");
    }

    [Fact]
    public void Parse_defaults_region_and_path_style()
    {
        var config = Valid();
        config.Remove("region");
        config.Remove("forcePathStyle");
        config.Remove("storageClass");

        var parsed = S3Config.Parse(config);

        parsed.Region.Should().Be(S3Config.DefaultRegion);
        parsed.ForcePathStyle.Should().BeTrue();
        parsed.StorageClass.Should().BeNull();
    }

    [Fact]
    public void Parse_without_bucket_throws_StorageException()
    {
        var config = Valid();
        config.Remove("bucket");

        var act = () => S3Config.Parse(config);

        act.Should().Throw<StorageException>().WithMessage("*bucket*");
    }

    [Fact]
    public void Parse_with_a_string_capacity_throws_StorageException()
    {
        var config = Valid();
        config["capacityBytes"] = "10737418240";

        var act = () => S3Config.Parse(config);

        act.Should().Throw<StorageException>().WithMessage("*capacityBytes*");
    }

    [Fact]
    public void Parse_never_puts_the_secret_in_the_failure_message()
    {
        var config = Valid();
        config["secretAccessKey"] = 42; // wrong type, so parsing fails while holding the value

        var act = () => S3Config.Parse(config);

        act.Should().Throw<StorageException>().Which.Message.Should().NotContain("42");
    }

    [Fact]
    public void ValidateConfig_accepts_a_good_config()
    {
        new S3AdapterFactory().ValidateConfig(Valid()).Should().BeEmpty();
    }

    [Theory]
    [InlineData("not a url")]
    [InlineData("ftp://s3.example.com")]
    [InlineData("/relative")]
    public void ValidateConfig_rejects_a_bad_endpoint(string endpoint)
    {
        var config = Valid();
        config["endpoint"] = endpoint;

        new S3AdapterFactory().ValidateConfig(config).Should().ContainSingle().Which.Should().Contain("endpoint");
    }

    [Theory]
    [InlineData("UPPER")]
    [InlineData("ab")]
    [InlineData("-leading")]
    [InlineData("trailing-")]
    [InlineData("under_score")]
    public void ValidateConfig_rejects_a_bad_bucket_name(string bucket)
    {
        var config = Valid();
        config["bucket"] = bucket;

        new S3AdapterFactory().ValidateConfig(config).Should().ContainSingle().Which.Should().Contain("bucket");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ValidateConfig_rejects_a_non_positive_capacity(long capacityBytes)
    {
        var config = Valid();
        config["capacityBytes"] = capacityBytes;

        new S3AdapterFactory().ValidateConfig(config).Should().ContainSingle().Which.Should().Contain("capacityBytes");
    }

    [Fact]
    public void ValidateConfig_rejects_an_empty_storage_class()
    {
        var config = Valid();
        config["storageClass"] = "  ";

        new S3AdapterFactory().ValidateConfig(config).Should().ContainSingle().Which.Should().Contain("storageClass");
    }

    /// <summary>A partition whose root was stored with a trailing slash must not turn into the key prefix
    /// <c>ps-ps//</c>: that is a real, different object path, and the bucket would stop mirroring the
    /// virtual tree the way any other S3 tool shows it (ADR-0002). Both the factory and the adapter
    /// constructor collapse it, so a root reaching either by itself is safe.</summary>
    [Theory]
    [InlineData("ps-ps")]
    [InlineData("ps-ps/")]
    [InlineData("ps-ps//")]
    [InlineData("ps-ps///")]
    public async Task A_root_with_trailing_slashes_still_yields_a_single_slash_prefix(string root)
    {
        var client = Substitute.For<IAmazonS3>();
        client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<GetObjectMetadataResponse>>(_ => throw new AmazonS3Exception(
                "not found", ErrorType.Sender, "NoSuchKey", "req-1", HttpStatusCode.NotFound));
        client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ListObjectsV2Response()));

        await using var adapter = S3ErrorMappingTests.Adapter(client, rootPrefix: root + "/");

        await adapter.StatAsync(ProviderPath.Parse("vol/a.bin"), CancellationToken.None);

        await client.Received(1).GetObjectMetadataAsync(
            Arg.Is<GetObjectMetadataRequest>(r => r.Key == "ps-ps/vol/a.bin"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void ConfigSchema_marks_both_credentials_secret()
    {
        var factory = new S3AdapterFactory();

        factory.ProviderKind.Should().Be("s3");
        factory.OAuth.Should().BeNull();
        factory.ConfigSchema.SecretFieldNames.Should().BeEquivalentTo(["accessKeyId", "secretAccessKey"]);
        factory.ConfigSchema.Validate(Valid()).Should().BeEmpty();
    }
}

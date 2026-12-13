using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Pure config parsing, schema and factory validation — no Drive, no network.
///
/// <para>Every credential planted here is a canary (<see cref="GoogleDriveTestClient"/>): the parser is
/// supposed to name a bad field, never quote its value, and two of the five fields are secrets.</para></summary>
public sealed class GoogleDriveConfigTests
{
    private const string ServerClientId = "server-wide.apps.googleusercontent.com";
    private const string ServerClientSecret = "CANARY-server-client-secret-9zQ";

    private static JsonObject Valid() => new()
    {
        ["clientId"] = GoogleDriveTestClient.ClientId,
        ["clientSecret"] = GoogleDriveTestClient.ClientSecret,
        ["refreshToken"] = GoogleDriveTestClient.RefreshToken,
        ["rootFolderId"] = "1AbCdEfGhIjKlMnOp",
        ["accountEmail"] = "someone@example.com",
    };

    [Fact]
    public void Parse_reads_every_field()
    {
        var config = GoogleDriveConfig.Parse(Valid(), new GdriveOptions());

        config.ClientId.Should().Be(GoogleDriveTestClient.ClientId);
        config.ClientSecret.Should().Be(GoogleDriveTestClient.ClientSecret);
        config.RefreshToken.Should().Be(GoogleDriveTestClient.RefreshToken);
        config.RootFolderId.Should().Be("1AbCdEfGhIjKlMnOp");
        config.AccountEmail.Should().Be("someone@example.com");
    }

    /// <summary>The normal setup: one OAuth client of the user's own in <c>providers.gdrive.*</c> and many
    /// Drive accounts on it.</summary>
    [Fact]
    public void Parse_falls_back_to_the_server_wide_client()
    {
        var config = Valid();
        config.Remove("clientId");
        config.Remove("clientSecret");

        var parsed = GoogleDriveConfig.Parse(config, Fallback());

        parsed.ClientId.Should().Be(ServerClientId);
        parsed.ClientSecret.Should().Be(ServerClientSecret);
    }

    [Fact]
    public void Parse_prefers_the_partitions_own_client_over_the_server_wide_one()
    {
        var parsed = GoogleDriveConfig.Parse(Valid(), Fallback());

        parsed.ClientId.Should().Be(GoogleDriveTestClient.ClientId);
        parsed.ClientSecret.Should().Be(GoogleDriveTestClient.ClientSecret);
    }

    [Theory]
    [InlineData("clientId")]
    [InlineData("clientSecret")]
    public void Parse_without_a_client_field_and_without_a_fallback_names_the_field(string field)
    {
        var config = Valid();
        config.Remove(field);

        var act = () => GoogleDriveConfig.Parse(config, new GdriveOptions());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Provider.Should().Be("gdrive");
        thrown.Message.Should().Contain($"'{field}'").And.Contain("providers.gdrive.");
    }

    [Fact]
    public void Parse_without_a_refresh_token_names_the_field_and_quotes_no_value()
    {
        var config = Valid();
        config.Remove("refreshToken");

        var act = () => GoogleDriveConfig.Parse(config, Fallback());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("'refreshToken'");
        AssertNoCredential(thrown);
    }

    /// <summary>A wrong-typed field is still a value somebody typed, and for a secret it is a value that
    /// must not be echoed back.</summary>
    [Fact]
    public void Parse_with_a_non_string_secret_names_the_field_and_quotes_no_value()
    {
        var config = Valid();
        config["refreshToken"] = 42;

        var act = () => GoogleDriveConfig.Parse(config, Fallback());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("'refreshToken'").And.Contain("must be a string");
        AssertNoCredential(thrown);
    }

    /// <summary>An empty string is not a credential: it has to be treated as absent, or a partition saved
    /// with a blank client id would build an adapter that authenticates as nobody.</summary>
    [Fact]
    public void Parse_treats_an_empty_string_as_absent()
    {
        var config = Valid();
        config["clientId"] = "";

        var parsed = GoogleDriveConfig.Parse(config, Fallback());

        parsed.ClientId.Should().Be(ServerClientId);
    }

    [Fact]
    public void The_schema_marks_exactly_the_two_credentials_secret()
    {
        Factory().ConfigSchema.SecretFieldNames.Should().Equal("clientSecret", "refreshToken");
    }

    [Fact]
    public void The_schema_requires_only_the_refresh_token()
    {
        var schema = Factory().ConfigSchema;

        schema.Fields.Where(f => f.Required).Select(f => f.Name).Should().Equal("refreshToken");
        schema.Fields.Select(f => f.Name).Should()
            .Equal("clientId", "clientSecret", "refreshToken", "rootFolderId", "accountEmail");
    }

    [Theory]
    [InlineData("short")]
    [InlineData("has spaces in it")]
    [InlineData("not/a/folder/id")]
    [InlineData("")]
    public void ValidateConfig_rejects_a_bad_rootFolderId(string rootFolderId)
    {
        var config = Valid();
        config["rootFolderId"] = rootFolderId;

        Factory().ValidateConfig(config).Should().ContainSingle().Which.Should().Contain("'rootFolderId'");
    }

    [Fact]
    public void ValidateConfig_accepts_a_real_rootFolderId()
    {
        Factory().ValidateConfig(Valid()).Should().BeEmpty();
    }

    [Fact]
    public void ValidateConfig_accepts_a_config_with_no_rootFolderId()
    {
        var config = Valid();
        config.Remove("rootFolderId");

        Factory().ValidateConfig(config).Should().BeEmpty();
    }

    /// <summary>The check that saves a 502 from a failed pre-flight: without a client anywhere, the partition
    /// is rejected at 400 naming the field.</summary>
    [Fact]
    public void ValidateConfig_reports_a_missing_client_when_there_is_no_server_wide_one()
    {
        var config = Valid();
        config.Remove("clientId");
        config.Remove("clientSecret");

        Factory(new GdriveOptions()).ValidateConfig(config).Should()
            .BeEquivalentTo(
            [
                "'clientId' is required: set it on the partition or as providers.gdrive.clientId.",
                "'clientSecret' is required: set it on the partition or as providers.gdrive.clientSecret.",
            ]);
    }

    [Fact]
    public void The_factory_is_the_gdrive_provider_and_offers_the_OAuth_flow()
    {
        var factory = Factory();

        factory.ProviderKind.Should().Be("gdrive");
        factory.OAuth.Should().NotBeNull();
        factory.OAuth!.ProviderKind.Should().Be("gdrive");
    }

    [Theory]
    [InlineData("a/b")]
    [InlineData("/")]
    public async Task CreateAsync_rejects_a_root_that_is_not_a_single_folder_name(string root)
    {
        var act = async () => await Factory().CreateAsync(
            new PartitionConfig("p_1", "drive", root, Valid()), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("single folder name");
    }

    [Fact]
    public async Task CreateAsync_builds_an_adapter_with_the_Drive_capabilities()
    {
        await using var adapter = await Factory().CreateAsync(
            new PartitionConfig("p_1", "drive", "ps-ps", Valid()), CancellationToken.None);

        adapter.Capabilities.Should().Be(
            AdapterCapabilities.ServerSideMove
            | AdapterCapabilities.ServerSideCopy
            | AdapterCapabilities.ReportsQuota
            | AdapterCapabilities.RangeRead
            | AdapterCapabilities.ProviderMd5
            | AdapterCapabilities.PreservesMtime);
    }

    private static void AssertNoCredential(Exception thrown)
    {
        var text = thrown.ToString();
        text.Should().NotContain(GoogleDriveTestClient.RefreshToken);
        text.Should().NotContain(GoogleDriveTestClient.ClientSecret);
        text.Should().NotContain(ServerClientSecret);
    }

    private static GdriveOptions Fallback() => new() { ClientId = ServerClientId, ClientSecret = ServerClientSecret };

    private static GoogleDriveAdapterFactory Factory(GdriveOptions? gdrive = null)
    {
        var settings = Substitute.For<IPspsSettings>();
        settings.Current.Returns(new PspsOptions { Providers = new ProvidersOptions { Gdrive = gdrive ?? Fallback() } });

        return new GoogleDriveAdapterFactory(settings, NullLoggerFactory.Instance, new GoogleDriveRateLimiters());
    }
}

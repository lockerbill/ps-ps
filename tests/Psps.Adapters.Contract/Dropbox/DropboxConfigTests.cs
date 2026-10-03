using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Parsing and validating a dropbox partition's <c>config_json</c> (DS §7.5). Every value planted
/// here is a canary: the adapter is never allowed to put an app secret or a refresh token into a message.</summary>
public sealed class DropboxConfigTests
{
    [Fact]
    public void Parse_prefers_the_partitions_own_app_key()
    {
        var config = DropboxConfig.Parse(
            new JsonObject { ["appKey"] = "partition-key", ["refreshToken"] = DropboxTestClient.RefreshToken },
            new DropboxOptions { AppKey = "server-key" });

        config.AppKey.Should().Be("partition-key");
    }

    [Fact]
    public void Parse_falls_back_to_the_server_wide_app_key()
    {
        var config = DropboxConfig.Parse(
            new JsonObject { ["refreshToken"] = DropboxTestClient.RefreshToken },
            new DropboxOptions { AppKey = "server-key" });

        config.AppKey.Should().Be("server-key");
        config.AppSecret.Should().BeNull("a PKCE app registers no secret (ADR-0022)");
        config.RefreshToken.Should().Be(DropboxTestClient.RefreshToken);
    }

    [Fact]
    public void Parse_without_any_app_key_names_the_setting_key()
    {
        var act = () => DropboxConfig.Parse(new JsonObject { ["refreshToken"] = DropboxTestClient.RefreshToken }, new DropboxOptions());

        act.Should().Throw<StorageException>().WithMessage("*appKey*providers.dropbox.appKey*");
    }

    [Fact]
    public void Parse_without_a_refresh_token_names_the_field_and_quotes_no_value()
    {
        var act = () => DropboxConfig.Parse(
            new JsonObject { ["appKey"] = "key", ["appSecret"] = DropboxTestClient.AppSecret },
            new DropboxOptions());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("refreshToken");
        thrown.Message.Should().NotContain(DropboxTestClient.AppSecret);
    }

    [Fact]
    public void Parse_of_a_wrong_typed_secret_quotes_no_value()
    {
        var act = () => DropboxConfig.Parse(
            new JsonObject { ["appKey"] = "key", ["refreshToken"] = 42 },
            new DropboxOptions());

        act.Should().Throw<StorageException>().Which.Message.Should().Contain("refreshToken").And.NotContain("42");
    }

    [Fact]
    public void Parse_keeps_the_optional_fields()
    {
        var config = DropboxConfig.Parse(
            new JsonObject
            {
                ["appKey"] = "key",
                ["appSecret"] = DropboxTestClient.AppSecret,
                ["refreshToken"] = DropboxTestClient.RefreshToken,
                ["accountEmail"] = "someone@example.com",
            },
            new DropboxOptions());

        config.AppSecret.Should().Be(DropboxTestClient.AppSecret);
        config.AccountEmail.Should().Be("someone@example.com");
    }

    [Fact]
    public void The_token_endpoint_is_dropboxs_own()
    {
        DropboxConfig.TokenEndpoint.ToString().Should().Be("https://api.dropboxapi.com/oauth2/token");
    }

    [Fact]
    public void The_schema_marks_exactly_the_app_secret_and_the_refresh_token_as_secret()
    {
        Factory().ConfigSchema.SecretFieldNames.Should().Equal("appSecret", "refreshToken");
    }

    /// <summary>Dropbox's own names for the OAuth client (<c>appKey</c>/<c>appSecret</c>) live in ONE place,
    /// <see cref="OAuthClientFields"/>, which the reauth path reads back with; the schema and the
    /// "required" problem are built from it rather than spelling the names again.</summary>
    [Fact]
    public void The_schema_names_its_client_fields_through_OAuthClientFields()
    {
        var factory = Factory();
        var (idField, secretField) = OAuthClientFields.For(factory.ProviderKind);

        factory.ConfigSchema.Fields.Should().ContainSingle(f => f.Name == idField).Which.Secret.Should().BeFalse();
        factory.ConfigSchema.Fields.Should().ContainSingle(f => f.Name == secretField).Which.Secret.Should().BeTrue();
        factory.ValidateConfig(new JsonObject { ["refreshToken"] = DropboxTestClient.RefreshToken })
            .Should().ContainSingle().Which.Should().StartWith($"'{idField}' is required");
    }

    [Fact]
    public void The_schema_requires_only_the_refresh_token()
    {
        Factory().ConfigSchema.Fields.Where(f => f.Required).Select(f => f.Name).Should().Equal("refreshToken");
    }

    [Fact]
    public void ValidateConfig_demands_an_app_key_from_somewhere()
    {
        var problems = Factory().ValidateConfig(new JsonObject { ["refreshToken"] = DropboxTestClient.RefreshToken });

        problems.Should().ContainSingle().Which.Should().Contain("providers.dropbox.appKey");
    }

    [Fact]
    public void ValidateConfig_is_satisfied_by_the_server_wide_app_key()
    {
        var factory = DropboxTestClient.Factory(new ScriptedHandler(), serverAppKey: "server-key");

        factory.ValidateConfig(new JsonObject { ["refreshToken"] = DropboxTestClient.RefreshToken }).Should().BeEmpty();
    }

    [Fact]
    public void The_factory_names_the_provider_kind()
    {
        Factory().ProviderKind.Should().Be("dropbox");
    }

    /// <summary>The factory builds the adapter without a single request: unlike OneDrive there is nothing to
    /// probe, because Dropbox has one hash kind for every account.</summary>
    [Fact]
    public async Task CreateAsync_issues_no_request()
    {
        var handler = new ScriptedHandler();

        await using var adapter = await DropboxTestClient.Factory(handler)
            .CreateAsync(DropboxTestClient.Partition(), CancellationToken.None);

        adapter.Should().NotBeNull();
        handler.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("/")]
    public async Task CreateAsync_defaults_an_empty_root_to_ps_ps(string root)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/x.bin"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:X", "x.bin", 1)));

        await using var adapter = await DropboxTestClient.Factory(handler)
            .CreateAsync(DropboxTestClient.Partition(root), CancellationToken.None);

        (await adapter.StatAsync(Psps.Core.Paths.ProviderPath.Parse("x.bin"), CancellationToken.None)).Should().NotBeNull();
    }

    /// <summary>A partition root that Dropbox would refuse is refused at build time, naming the rule.</summary>
    [Fact]
    public async Task CreateAsync_refuses_a_root_dropbox_would_refuse()
    {
        var act = async () => await DropboxTestClient.Factory(new ScriptedHandler())
            .CreateAsync(DropboxTestClient.Partition("ps-ps."), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>().WithMessage("*space or a period*");
    }

    private static DropboxAdapterFactory Factory() => DropboxTestClient.Factory(new ScriptedHandler());
}

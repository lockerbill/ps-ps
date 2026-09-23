using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Parsing and validating a onedrive partition's <c>config_json</c> (DS §7.4). Every value planted
/// here is a canary: the adapter is never allowed to put a client secret or a refresh token into a message,
/// so a failure that quotes one is visible rather than hoped against.</summary>
public sealed class OneDriveConfigTests
{
    [Fact]
    public void Parse_prefers_the_partitions_own_client_id()
    {
        var config = OneDriveConfig.Parse(
            new JsonObject
            {
                ["clientId"] = "partition-client",
                ["refreshToken"] = OneDriveTestClient.RefreshToken,
            },
            new OnedriveOptions { ClientId = "server-client" });

        config.ClientId.Should().Be("partition-client");
    }

    [Fact]
    public void Parse_falls_back_to_the_server_wide_client_id()
    {
        var config = OneDriveConfig.Parse(
            new JsonObject { ["refreshToken"] = OneDriveTestClient.RefreshToken },
            new OnedriveOptions { ClientId = "server-client" });

        config.ClientId.Should().Be("server-client");
    }

    [Fact]
    public void Parse_without_any_client_id_names_the_setting_key()
    {
        var act = () => OneDriveConfig.Parse(new JsonObject { ["refreshToken"] = OneDriveTestClient.RefreshToken }, new OnedriveOptions());

        act.Should().Throw<StorageException>().WithMessage("*clientId*providers.onedrive.clientId*");
    }

    /// <summary>The refresh token is a secret: the failure names the FIELD and what to do about it, and the
    /// value never appears — not the one that is missing, and not the one that is wrong-typed.</summary>
    [Fact]
    public void Parse_without_a_refresh_token_names_the_field_and_quotes_no_value()
    {
        var act = () => OneDriveConfig.Parse(
            new JsonObject { ["clientId"] = "cid", ["clientSecret"] = OneDriveTestClient.ClientSecret },
            new OnedriveOptions());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("refreshToken");
        thrown.Message.Should().NotContain(OneDriveTestClient.ClientSecret);
    }

    [Fact]
    public void Parse_of_a_wrong_typed_secret_quotes_no_value()
    {
        var act = () => OneDriveConfig.Parse(
            new JsonObject { ["clientId"] = "cid", ["refreshToken"] = 42 },
            new OnedriveOptions());

        act.Should().Throw<StorageException>().Which.Message.Should().Contain("refreshToken").And.NotContain("42");
    }

    [Fact]
    public void Parse_defaults_the_tenant_to_common()
    {
        var config = OneDriveConfig.Parse(
            new JsonObject { ["clientId"] = "cid", ["refreshToken"] = OneDriveTestClient.RefreshToken },
            new OnedriveOptions());

        config.Tenant.Should().Be("common");
        config.ClientSecret.Should().BeNull("a public client registers none (ADR-0022)");
        config.DriveId.Should().BeNull();
        config.DriveType.Should().BeNull();
        config.TokenEndpoint.ToString().Should().Be("https://login.microsoftonline.com/common/oauth2/v2.0/token");
    }

    [Fact]
    public void Parse_keeps_an_explicit_tenant()
    {
        var config = OneDriveConfig.Parse(
            new JsonObject
            {
                ["clientId"] = "cid",
                ["refreshToken"] = OneDriveTestClient.RefreshToken,
                ["tenant"] = "contoso.onmicrosoft.com",
                ["driveId"] = "b!abcdef",
                ["driveType"] = "business",
                ["accountEmail"] = "someone@contoso.com",
            },
            new OnedriveOptions());

        config.Tenant.Should().Be("contoso.onmicrosoft.com");
        config.DriveId.Should().Be("b!abcdef");
        config.DriveType.Should().Be("business");
        config.AccountEmail.Should().Be("someone@contoso.com");
    }

    /// <summary>The tenant becomes a URL path segment (<c>OneDriveConfig.TokenEndpoint</c> and the OAuth
    /// flow's consent/token URLs), so a bad one is refused at parse time rather than escaped — and the
    /// message names the field, not the value, since it is untrusted input from wherever the config
    /// came.</summary>
    [Theory]
    [InlineData("bad tenant with spaces")]
    [InlineData("../escape")]
    [InlineData("tenant/with/slash")]
    public void Parse_rejects_a_malformed_tenant(string tenant)
    {
        var act = () => OneDriveConfig.Parse(
            new JsonObject
            {
                ["clientId"] = "cid",
                ["refreshToken"] = OneDriveTestClient.RefreshToken,
                ["tenant"] = tenant,
            },
            new OnedriveOptions());

        var thrown = act.Should().Throw<StorageException>().Which;
        thrown.Message.Should().Contain("tenant");
        thrown.Message.Should().NotContain(tenant);
    }

    [Theory]
    [InlineData("common")]
    [InlineData("organizations")]
    [InlineData("consumers")]
    [InlineData("contoso.onmicrosoft.com")]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    public void Parse_accepts_every_valid_tenant_shape(string tenant)
    {
        var config = OneDriveConfig.Parse(
            new JsonObject
            {
                ["clientId"] = "cid",
                ["refreshToken"] = OneDriveTestClient.RefreshToken,
                ["tenant"] = tenant,
            },
            new OnedriveOptions());

        config.Tenant.Should().Be(tenant);
    }

    [Fact]
    public void The_schema_marks_exactly_the_client_secret_and_the_refresh_token_as_secret()
    {
        Factory().ConfigSchema.SecretFieldNames.Should().Equal("clientSecret", "refreshToken");
    }

    [Fact]
    public void The_schema_requires_only_the_refresh_token()
    {
        var required = Factory().ConfigSchema.Fields.Where(f => f.Required).Select(f => f.Name);

        required.Should().Equal("refreshToken");
    }

    [Theory]
    [InlineData("b!x")]                 // shorter than six characters
    [InlineData("drive id with spaces")]
    [InlineData("drive/id")]
    public void ValidateConfig_rejects_a_malformed_drive_id(string driveId)
    {
        var problems = Factory().ValidateConfig(new JsonObject
        {
            ["clientId"] = "cid",
            ["refreshToken"] = OneDriveTestClient.RefreshToken,
            ["driveId"] = driveId,
        });

        problems.Should().ContainSingle().Which.Should().Contain("driveId");
    }

    [Theory]
    [InlineData("personal")]
    [InlineData("business")]
    [InlineData("documentLibrary")]
    public void ValidateConfig_accepts_the_three_drive_types(string driveType)
    {
        Factory().ValidateConfig(new JsonObject
        {
            ["clientId"] = "cid",
            ["refreshToken"] = OneDriveTestClient.RefreshToken,
            ["driveType"] = driveType,
        }).Should().BeEmpty();
    }

    [Fact]
    public void ValidateConfig_rejects_an_unknown_drive_type()
    {
        var problems = Factory().ValidateConfig(new JsonObject
        {
            ["clientId"] = "cid",
            ["refreshToken"] = OneDriveTestClient.RefreshToken,
            ["driveType"] = "sharepoint",
        });

        problems.Should().ContainSingle().Which.Should().Contain("driveType");
    }

    /// <summary>The check the schema cannot express: the client id may come from the server-wide settings
    /// instead, so "required" is about the PAIR, not about the field.</summary>
    /// <summary>The M10.9 fix round 1 carried item: <c>ValidateConfig</c> checks the same tenant shape
    /// <see cref="OneDriveOAuthFlow.Start"/> and <see cref="OneDriveConfig.Parse"/> already enforce, so a bad
    /// <c>--tenant</c> is a 400 naming the field at <c>partition add</c> rather than surfacing later as an
    /// unmapped provider failure.</summary>
    [Fact]
    public void ValidateConfig_rejects_a_malformed_tenant()
    {
        var problems = Factory().ValidateConfig(new JsonObject
        {
            ["clientId"] = "cid",
            ["refreshToken"] = OneDriveTestClient.RefreshToken,
            ["tenant"] = "bad tenant!/../",
        });

        problems.Should().ContainSingle().Which.Should().Contain("tenant");
    }

    [Fact]
    public void ValidateConfig_accepts_a_well_formed_tenant()
    {
        Factory().ValidateConfig(new JsonObject
        {
            ["clientId"] = "cid",
            ["refreshToken"] = OneDriveTestClient.RefreshToken,
            ["tenant"] = "contoso.onmicrosoft.com",
        }).Should().BeEmpty();
    }

    [Fact]
    public void ValidateConfig_demands_a_client_id_from_somewhere()
    {
        var problems = Factory().ValidateConfig(new JsonObject { ["refreshToken"] = OneDriveTestClient.RefreshToken });

        problems.Should().ContainSingle().Which.Should().Contain("providers.onedrive.clientId");
    }

    [Fact]
    public void ValidateConfig_is_satisfied_by_the_server_wide_client_id()
    {
        var factory = OneDriveTestClient.Factory(new ScriptedHandler(), serverClientId: "server-client");

        factory.ValidateConfig(new JsonObject { ["refreshToken"] = OneDriveTestClient.RefreshToken }).Should().BeEmpty();
    }

    [Fact]
    public void The_factory_names_the_provider_kind()
    {
        Factory().ProviderKind.Should().Be("onedrive");
    }

    private static OneDriveAdapterFactory Factory() => OneDriveTestClient.Factory(new ScriptedHandler());
}

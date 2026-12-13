using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Cli;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps auth s3 create|list|revoke</c> (FS §12.2), driven through the real CLI entry point against
/// a <see cref="PspsFactory"/> server, like the <c>auth key</c> tests in <see cref="CliTests"/>.</summary>
public sealed class AuthS3CommandsTests : IAsyncLifetime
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
    public async Task Create_prints_the_access_key_id_and_the_secret_once()
    {
        var create = await _cli.RunAsync("auth", "s3", "create", "--name", "cli-s3", "--scope", "rw");

        create.Exit.Should().Be(ExitCodes.Ok);
        create.Out.Should().Contain("Access key id: PSPS");
        create.Out.Should().Contain("Secret access key: ");
        create.Out.Should().Contain("Store the secret now; it is not shown again.");

        var secret = Regex.Match(create.Out, @"Secret access key: (\S+)").Groups[1].Value;
        secret.Should().HaveLength(40);

        var list = await _cli.RunAsync("auth", "s3", "list");
        list.Exit.Should().Be(ExitCodes.Ok);
        list.Out.Should().Contain("cli-s3");
        list.Out.Should().Contain("ACCESS KEY ID");
        list.Out.Should().NotContain(secret);
    }

    [Fact]
    public async Task Revoke_marks_a_credential_revoked()
    {
        var create = await _cli.RunAsync("auth", "s3", "create", "--name", "cli-s3-revoke", "--scope", "ro", "--json");
        create.Exit.Should().Be(ExitCodes.Ok);
        using var doc = JsonDocument.Parse(create.Out);
        var id = doc.RootElement.GetProperty("credential").GetProperty("id").GetString()!;

        var revoke = await _cli.RunAsync("auth", "s3", "revoke", id);
        revoke.Exit.Should().Be(ExitCodes.Ok);
        revoke.Out.Should().Contain(id);

        var list = await _cli.RunAsync("auth", "s3", "list", "--json");
        using var listDoc = JsonDocument.Parse(list.Out);
        var revoked = listDoc.RootElement.EnumerateArray().First(e => e.GetProperty("id").GetString() == id);
        revoked.GetProperty("revokedAt").ValueKind.Should().NotBe(JsonValueKind.Null);
        revoked.TryGetProperty("secretAccessKey", out _).Should().BeFalse();
    }

    [Fact]
    public async Task Create_with_the_admin_scope_fails()
    {
        var create = await _cli.RunAsync("auth", "s3", "create", "--name", "cli-s3-admin", "--scope", "admin");

        create.Exit.Should().NotBe(ExitCodes.Ok);
        create.Out.Should().NotContain("Secret access key");
    }
}

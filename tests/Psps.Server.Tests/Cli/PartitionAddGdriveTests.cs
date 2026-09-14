using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Cli;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Fakes;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition add gdrive</c> (FS §17, §4.2): the CLI opens a loopback listener, asks the
/// server for a consent URL, relays the authorisation code back and never sees a token. The server here
/// registers a <see cref="FakeOAuthAdapterFactory"/> under the <c>gdrive</c> kind, so the command under test
/// is the real one and only the provider behind it is fake; the test itself plays the browser.
///
/// <para>No <c>providers.gdrive.*</c> settings are configured, which is what makes the last fact — the
/// server's "no client secret" 400 surfacing as a usage error — meaningful.</para></summary>
public sealed class PartitionAddGdriveTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
            options.ConfigureServices = services =>
                services.AddSingleton<IStorageAdapterFactory>(new FakeOAuthAdapterFactory("gdrive")));

        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Add_gdrive_relays_the_code_and_creates_the_partition()
    {
        var ct = TestContext.Current.CancellationToken;

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "gdrive",
            "--name", "acct",
            "--client-id", "test-client",
            "--client-secret", "shhh",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("acct");
        result.Out.Should().NotContain("shhh", "the CLI never echoes the client secret");

        var show = await _cli.RunAsync(ct, "partition", "show", "acct");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("provider: gdrive");
        show.Out.Should().Contain("\"refreshToken\":\"***\"");
        show.Out.Should().Contain(FakeOAuthFlow.AccountEmail);
    }

    [Fact]
    public async Task Add_gdrive_reads_the_client_secret_from_PSPS_GDRIVE_CLIENT_SECRET()
    {
        var ct = TestContext.Current.CancellationToken;
        _cli.EnvironmentVariables["PSPS_GDRIVE_CLIENT_SECRET"] = "from-the-environment";

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "gdrive",
            "--name", "acct-env",
            "--client-id", "test-client",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("acct-env");
        result.Out.Should().NotContain("from-the-environment");
    }

    [Fact]
    public async Task Add_gdrive_without_a_client_secret_anywhere_surfaces_the_servers_400()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _cli.RunAsync(
            ct,
            "partition", "add", "gdrive",
            "--name", "acct-nosecret",
            "--client-id", "test-client",
            "--no-browser");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("providers.gdrive.clientSecret");
    }
}

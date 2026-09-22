using System.Net;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Fakes;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition add onedrive</c> (FS §17, §4.2): the same loopback flow as
/// <c>partition add gdrive</c>, but against a PUBLIC OAuth client (ADR-0022) — the server registers a
/// <see cref="FakeOAuthAdapterFactory"/> under the <c>onedrive</c> kind with <c>publicClient: true</c>, so
/// no client secret is demanded anywhere in this flow, matching the real <see cref="Psps.Adapters.OneDrive.OneDriveOAuthFlow"/>.
///
/// <para>The command under test is the real one and only the provider behind it is fake; the test itself
/// plays the browser.</para></summary>
public sealed class PartitionAddOnedriveTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
            options.ConfigureServices = services =>
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory("onedrive", publicClient: true)));

        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Add_onedrive_relays_the_code_and_creates_the_partition_with_no_client_secret()
    {
        var ct = TestContext.Current.CancellationToken;

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od",
            "--client-id", "test-client",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain($"added partition 'od'");

        var show = await _cli.RunAsync(ct, "partition", "show", "od");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("provider: onedrive");
        show.Out.Should().Contain("\"refreshToken\":\"***\"");
        show.Out.Should().Contain(FakeOAuthFlow.AccountEmail);
    }

    [Fact]
    public async Task Add_onedrive_carries_drive_id_and_tenant_into_the_config()
    {
        var ct = TestContext.Current.CancellationToken;

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od-drive",
            "--client-id", "test-client",
            "--drive-id", "b!driveIdCanary",
            "--tenant", "contoso.onmicrosoft.com",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);

        var show = await _cli.RunAsync(ct, "partition", "show", "od-drive");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("b!driveIdCanary");
        show.Out.Should().Contain("contoso.onmicrosoft.com");
    }

    [Fact]
    public async Task Add_onedrive_reads_the_client_secret_from_PSPS_ONEDRIVE_CLIENT_SECRET()
    {
        var ct = TestContext.Current.CancellationToken;
        _cli.EnvironmentVariables["PSPS_ONEDRIVE_CLIENT_SECRET"] = "from-the-environment";

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od-env",
            "--client-id", "test-client",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("od-env");
        result.Out.Should().NotContain("from-the-environment");
    }

    /// <summary>Unlike gdrive, no client secret anywhere is not an error: OneDrive's registered application
    /// is a public client (ADR-0022), so the flow works with only a client id.</summary>
    [Fact]
    public async Task Add_onedrive_needs_no_client_secret_at_all()
    {
        var ct = TestContext.Current.CancellationToken;

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od-nosecret",
            "--client-id", "test-client",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("od-nosecret");
    }

    /// <summary>A client ID is still required — only the SECRET is optional for a public client. Without
    /// one anywhere (no <c>--client-id</c>, no <c>providers.onedrive.clientId</c>), the server's 400 names
    /// the setting.</summary>
    [Fact]
    public async Task Add_onedrive_without_a_client_id_anywhere_surfaces_the_servers_400()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od-noclient",
            "--no-browser");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("providers.onedrive.clientId");
    }
}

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

    /// <summary><c>--tenant</c> has to reach the consent URL itself, not just the finished partition's
    /// config: <see cref="FakeOAuthFlow.Start"/> echoes <see cref="Psps.Core.Abstractions.Storage.OAuthClientCredentials.Tenant"/>
    /// into the URL it builds, which only happens if the CLI passed it all the way through
    /// <c>BeginPartitionOAuthAsync</c> (before the partition — and its config — exist at all).</summary>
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

        var printed = await _cli.WaitForOutputAsync(FakeOAuthBrowser.AuthorizeUrlPrefix, ct);
        printed.Should().Contain("tenant=contoso.onmicrosoft.com");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);

        var show = await _cli.RunAsync(ct, "partition", "show", "od-drive");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("b!driveIdCanary");
        show.Out.Should().Contain("contoso.onmicrosoft.com");
    }

    /// <summary>Proves the env var actually reached the request, not merely that the raw value never got
    /// echoed back (which would be true even if the CLI never read <c>PSPS_ONEDRIVE_CLIENT_SECRET</c> at
    /// all, since <c>clientSecret</c> is optional and a partition built with none set would echo nothing
    /// either). <c>partition show</c> afterwards has to report a (masked) <c>clientSecret</c> field at
    /// all — absent that assertion, this fact bites on nothing.</summary>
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

        var show = await _cli.RunAsync(ct, "partition", "show", "od-env");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("\"clientSecret\":\"***\"");
        show.Out.Should().NotContain("from-the-environment");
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

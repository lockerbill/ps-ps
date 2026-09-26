using System.Net;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Fakes;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition add dropbox</c> (FS §17, §4.2): the same loopback flow as
/// <c>partition add onedrive</c>, against a PUBLIC OAuth client (ADR-0022) — the server registers a
/// <see cref="FakeOAuthAdapterFactory"/> under the <c>dropbox</c> kind with <c>publicClient: true</c>, so no
/// app secret is demanded anywhere in this flow, matching the real <see cref="Psps.Adapters.Dropbox.DropboxOAuthFlow"/>.
///
/// <para>The command under test is the real one and only the provider behind it is fake; the test itself
/// plays the browser.</para></summary>
public sealed class PartitionAddDropboxTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
            options.ConfigureServices = services =>
                services.ReplaceAdapterFactory(new FakeOAuthAdapterFactory("dropbox", publicClient: true)));

        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    /// <summary>Proves the app key really lands under its OWN config field, <c>appKey</c> — not the generic
    /// <c>clientId</c> the OAuth wire contract carries it as; the fake's schema declares Dropbox's real field
    /// names (<see cref="FakeOAuthAdapterFactory"/>), so a regression that wrote the wire name instead would
    /// fail schema validation rather than pass unnoticed. No <c>appSecret</c> was given, so the stored config
    /// must not have one either.</summary>
    [Fact]
    public async Task Add_dropbox_relays_the_code_and_creates_the_partition_with_the_app_key_stored_and_no_secret()
    {
        var ct = TestContext.Current.CancellationToken;

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "dropbox",
            "--name", "dbx",
            "--app-key", "test-app-key",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain($"added partition 'dbx'");

        var show = await _cli.RunAsync(ct, "partition", "show", "dbx");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("provider: dropbox");
        show.Out.Should().Contain("\"appKey\":\"test-app-key\"");
        show.Out.Should().Contain("\"refreshToken\":\"***\"");
        show.Out.Should().Contain(FakeOAuthFlow.AccountEmail);
        show.Out.Should().NotContain("clientId", "the wire field name must not leak into the stored config");
        show.Out.Should().NotContain("appSecret", "no --app-secret was given, so none should have been stored");
    }

    /// <summary>Proves the env var actually reached the request, not merely that the raw value never got
    /// echoed back (which would be true even if the CLI never read <c>PSPS_DROPBOX_APP_SECRET</c> at all,
    /// since <c>appSecret</c> is optional and a partition built with none set would echo nothing either).
    /// <c>partition show</c> afterwards has to report a (masked) <c>appSecret</c> field — Dropbox's OWN
    /// config field name, not the generic <c>clientSecret</c> — or this fact bites on nothing.</summary>
    [Fact]
    public async Task Add_dropbox_reads_the_app_secret_from_PSPS_DROPBOX_APP_SECRET()
    {
        var ct = TestContext.Current.CancellationToken;
        _cli.EnvironmentVariables["PSPS_DROPBOX_APP_SECRET"] = "from-the-environment";

        var run = _cli.RunAsync(
            ct,
            "partition", "add", "dropbox",
            "--name", "dbx-env",
            "--app-key", "test-app-key",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("dbx-env");
        result.Out.Should().NotContain("from-the-environment");

        var show = await _cli.RunAsync(ct, "partition", "show", "dbx-env");
        show.Exit.Should().Be(ExitCodes.Ok, show.Err);
        show.Out.Should().Contain("\"appSecret\":\"***\"");
        show.Out.Should().NotContain("from-the-environment");
    }

    /// <summary>An app key is still required — only the SECRET is optional for a public client. Without one
    /// anywhere (no <c>--app-key</c>, no <c>providers.dropbox.appKey</c>), the server's 400 names BOTH
    /// spellings: the setting under Dropbox's own field name, and the generic <c>clientId</c> that
    /// <c>oauth/start</c> (and so <c>--app-key</c>) actually carries it as — a hint naming only
    /// <c>appKey</c> sends a REST caller looking for a request field that does not exist
    /// (<c>OAuthClientFields</c>' alias map).</summary>
    [Fact]
    public async Task Add_dropbox_without_an_app_key_anywhere_surfaces_the_servers_400()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _cli.RunAsync(
            ct,
            "partition", "add", "dropbox",
            "--name", "dbx-noclient",
            "--no-browser");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("providers.dropbox.appKey");
        result.Err.Should().Contain("'clientId'", "that is the oauth/start field the app key travels in");
    }
}

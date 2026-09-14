using System.Net;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Cli;
using Psps.Core.Abstractions.Storage;
using Psps.Server.Tests.Fakes;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps partition reauth</c> (FS §4.3, §17): the same loopback flow as <c>partition add</c>, but
/// against a partition that already exists — the grant lapsed and only <c>config.refreshToken</c> is
/// replaced. A partition whose provider has no OAuth flow at all is a usage error, not a hang.</summary>
public sealed class PartitionReauthTests : IAsyncLifetime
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
    public async Task Reauth_runs_the_flow_again_and_reports_the_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        await AddGdrivePartitionAsync("stale", ct);

        var run = _cli.RunAsync(ct, "partition", "reauth", "stale", "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
        result.Out.Should().Contain("stale");

        var show = await _cli.RunAsync(ct, "partition", "show", "stale");
        show.Out.Should().Contain("\"refreshToken\":\"***\"");
        show.Out.Should().Contain("health: ok");
    }

    [Fact]
    public async Task Reauth_on_a_partition_whose_provider_has_no_oauth_flow_is_a_usage_error()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _cli.RunAsync(ct, "partition", "reauth", "local-1", "--no-browser");

        result.Exit.Should().Be(ExitCodes.Usage);
        result.Err.Should().Contain("no OAuth flow");
    }

    private async Task AddGdrivePartitionAsync(string name, CancellationToken ct)
    {
        var run = _cli.RunAsync(
            ct,
            "partition", "add", "gdrive",
            "--name", name,
            "--client-id", "test-client",
            "--client-secret", "shhh",
            "--no-browser");

        (await FakeOAuthBrowser.FollowAsync(_cli, FakeOAuthFlow.GoodCode, ct)).Should().Be(HttpStatusCode.OK);

        var result = await run;
        result.Exit.Should().Be(ExitCodes.Ok, result.Err);
    }
}

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Cli;
using Psps.Server.Tests.Fakes;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary>What the three OAuth <c>partition add</c> commands share (<c>PartitionCommands.BuildAddOAuth</c>)
/// that is not about any one provider. Each provider's own flow is pinned in its own file
/// (<see cref="PartitionAddGdriveTests"/>, <see cref="PartitionAddOnedriveTests"/>,
/// <see cref="PartitionAddDropboxTests"/>).</summary>
public sealed class PartitionAddOAuthTests : IAsyncLifetime
{
    private readonly FakeOAuthAdapterFactory _provider = new("onedrive", publicClient: true);
    private PspsFactory _factory = null!;
    private CliRunner _cli = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(options =>
            options.ConfigureServices = services => services.ReplaceAdapterFactory(_provider));

        _cli = new CliRunner(_factory);
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    /// <summary><c>PartitionService.StartFlowOrDiscard</c>: <c>oauth/start</c> registers the pending state
    /// BEFORE the flow builds its consent URL (the URL has to carry it), so a flow that then refuses to start
    /// — here a tenant it rejects, OneDrive's one such case — must take that state back out. Otherwise the CLI
    /// reports the 400 and gives up, while the server keeps a pending flow nobody was ever shown for its whole
    /// ten-minute TTL. Proven from the outside: the state the flow was handed no longer completes an add.</summary>
    [Fact]
    public async Task A_flow_that_refuses_to_start_is_discarded_so_its_state_never_completes()
    {
        var ct = TestContext.Current.CancellationToken;

        var result = await _cli.RunAsync(
            ct,
            "partition", "add", "onedrive",
            "--name", "od-refused",
            "--client-id", "test-client",
            "--tenant", FakeOAuthFlow.RefusedTenant,
            "--no-browser");

        result.Exit.Should().Be(ExitCodes.Usage, result.Err);
        result.Err.Should().Contain("tenant");
        var abandoned = _provider.Flow.LastStartedState;
        abandoned.Should().NotBeNullOrEmpty("the flow was started, and was handed the state it then refused to build a URL for");

        using var client = _factory.CreateClient();
        using var completed = await client.PostAsJsonAsync(
            "/v1/partitions",
            new
            {
                name = "od-refused",
                provider = "onedrive",
                config = new { },
                oauth = new { state = abandoned, code = FakeOAuthFlow.GoodCode },
            },
            ct);

        completed.StatusCode.Should().Be(HttpStatusCode.BadRequest, await completed.Content.ReadAsStringAsync(ct));
        (await Envelope.ReadAsync(completed, ct)).Message.Should().Contain("oauth state unknown or expired");
    }
}

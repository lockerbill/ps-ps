using System.Net;
using FluentAssertions;
using Psps.Cli;
using Psps.Cli.OAuth;

namespace Psps.Server.Tests.Cli;

/// <summary>The CLI half of the server-mediated OAuth flow (FS §4.2, DS §7.3): a loopback listener on
/// <c>127.0.0.1</c> that the provider redirects the browser to, and which hands the authorisation code back
/// to the command so it can relay it to the server. The tests play the browser with a real
/// <see cref="HttpClient"/>, because a real socket is the whole point of the class.</summary>
public sealed class LoopbackListenerTests
{
    private const string State = "the-state";

    [Fact]
    public async Task A_callback_with_the_right_state_resolves_the_code_and_answers_a_page()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new LoopbackListener();
        listener.RedirectUri.Should().StartWith("http://127.0.0.1:").And.EndWith("/callback/");

        var waiting = listener.WaitForCodeAsync(State, TimeSpan.FromSeconds(30), ct);

        using var browser = new HttpClient();
        using var response = await browser.GetAsync(CallbackUri(listener, "abc", State), ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await response.Content.ReadAsStringAsync(ct);
        page.Should().Contain("close this tab");

        (await waiting).Should().Be("abc");
    }

    [Fact]
    public async Task A_callback_with_the_wrong_state_is_400_and_the_listener_keeps_waiting()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new LoopbackListener();

        var waiting = listener.WaitForCodeAsync(State, TimeSpan.FromSeconds(30), ct);

        using var browser = new HttpClient();
        using var forged = await browser.GetAsync(CallbackUri(listener, "forged", "someone-elses-state"), ct);
        forged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        waiting.IsCompleted.Should().BeFalse("a callback that does not present this flow's state proves nothing");

        using var real = await browser.GetAsync(CallbackUri(listener, "abc", State), ct);
        real.StatusCode.Should().Be(HttpStatusCode.OK);
        (await waiting).Should().Be("abc");
    }

    [Fact]
    public async Task A_callback_that_never_arrives_times_out_as_a_usage_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new LoopbackListener();

        var act = () => listener.WaitForCodeAsync(State, TimeSpan.FromMilliseconds(200), ct);

        (await act.Should().ThrowAsync<CliUsageException>()).Which.Message.Should().Contain("timed out");
    }

    [Fact]
    public async Task A_callback_carrying_an_oauth_error_fails_the_wait_instead_of_hanging()
    {
        var ct = TestContext.Current.CancellationToken;
        using var listener = new LoopbackListener();

        var waiting = listener.WaitForCodeAsync(State, TimeSpan.FromSeconds(30), ct);

        using var browser = new HttpClient();
        using var response = await browser.GetAsync(
            $"{listener.RedirectUri}?error=access_denied&state={Uri.EscapeDataString(State)}",
            ct);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var act = async () => await waiting;
        (await act.Should().ThrowAsync<CliUsageException>()).Which.Message.Should().Contain("access_denied");
    }

    private static string CallbackUri(LoopbackListener listener, string code, string state) =>
        $"{listener.RedirectUri}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(state)}";
}

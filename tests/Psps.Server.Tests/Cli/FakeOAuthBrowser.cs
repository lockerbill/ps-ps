using System.Net;

namespace Psps.Server.Tests.Cli;

/// <summary>Plays the browser for a CLI OAuth flow driven by <c>Psps.Server.Tests.Fakes.FakeOAuthFlow</c>:
/// waits for the running command to print the consent URL, reads the <c>state</c> and the loopback
/// <c>redirect</c> the fake echoes into it, and calls that redirect back with an authorisation code — which
/// is exactly what a real browser does after the user clicks "allow".</summary>
internal static class FakeOAuthBrowser
{
    /// <summary>The start of every URL <c>FakeOAuthFlow.Start</c> builds.</summary>
    public const string AuthorizeUrlPrefix = "https://fake.example/authorize?";

    /// <summary>Follows the consent URL the run in progress has printed and returns the status the loopback
    /// listener answered the callback with.</summary>
    public static async Task<HttpStatusCode> FollowAsync(CliRunner cli, string code, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cli);

        var output = await cli.WaitForOutputAsync(AuthorizeUrlPrefix, ct).ConfigureAwait(false);
        var query = ParseQuery(new Uri(ExtractUrl(output)).Query);

        var callback = $"{query["redirect"]}?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(query["state"])}";

        using var browser = new HttpClient();
        using var response = await browser.GetAsync(callback, ct).ConfigureAwait(false);
        return response.StatusCode;
    }

    private static string ExtractUrl(string output)
    {
        var start = output.IndexOf(AuthorizeUrlPrefix, StringComparison.Ordinal);
        var end = output.IndexOfAny([' ', '\r', '\n'], start);
        return end < 0 ? output[start..] : output[start..end];
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            values[Uri.UnescapeDataString(pair[..separator])] = Uri.UnescapeDataString(pair[(separator + 1)..]);
        }

        return values;
    }
}

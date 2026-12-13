using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Psps.Cli.OAuth;

/// <summary>The browser half of the server-mediated OAuth flow (FS §4.2, DS §7.3, ADR-0020): a one-shot HTTP
/// listener on <c>http://127.0.0.1:&lt;ephemeral&gt;/callback/</c> that the provider redirects the user's
/// browser to once consent is given. It reads the authorisation code out of the redirect and hands it to the
/// command, which relays it to the SERVER — the CLI never holds the OAuth client secret and never sees a
/// token.
///
/// <para>Loopback only: the redirect URI is what the provider is told to send the browser to, so binding
/// anything wider would invite another machine to answer the flow. A callback that does not present this
/// flow's <c>state</c> is answered 400 and otherwise ignored, and the listener keeps waiting for the real
/// one.</para></summary>
public sealed class LoopbackListener : IDisposable
{
    /// <summary>How long a command waits for the browser before giving up. Generous, because signing in and
    /// picking an account can involve a password manager, a second device and a coffee.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(5);

    private readonly HttpListener _listener = new();

    public LoopbackListener()
    {
        RedirectUri = string.Create(CultureInfo.InvariantCulture, $"http://127.0.0.1:{FreePort()}/callback/");
        _listener.Prefixes.Add(RedirectUri);
        _listener.Start();
    }

    /// <summary>The redirect URI to register with the flow — an absolute loopback URL with a trailing slash,
    /// which is what <see cref="HttpListener"/> prefixes require and what Google's "Desktop app" client
    /// accepts on any port.</summary>
    public string RedirectUri { get; }

    /// <summary>Waits for the provider to redirect the browser here and returns the authorisation code.
    /// A callback whose <c>state</c> is not <paramref name="state"/> is refused with a 400 and does not end
    /// the wait; one carrying an OAuth <c>error</c> (a declined consent, say) ends it as a usage error rather
    /// than leaving the user staring at a command that never returns.</summary>
    /// <exception cref="CliUsageException">The wait timed out, or the provider reported an error.</exception>
    public async Task<string> WaitForCodeAsync(string state, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(state);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        // Stopping the listener is what unblocks GetContextAsync: it has no cancellable overload.
        using var registration = cts.Token.Register(_listener.Stop);

        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                throw new CliUsageException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"timed out after {timeout.TotalMinutes:0.#} minutes waiting for the browser to come back; run the command again."));
            }

            var query = ParseQuery(context.Request.Url?.Query ?? "");

            if (!query.TryGetValue("state", out var echoed) || !CryptographicEquals(echoed, state))
            {
                await RespondAsync(context, HttpStatusCode.BadRequest, "This callback is not for the authorisation in progress.").ConfigureAwait(false);
                continue;
            }

            if (query.TryGetValue("error", out var error) && !string.IsNullOrEmpty(error))
            {
                await RespondAsync(context, HttpStatusCode.BadRequest, "Authorisation was not granted. You can close this tab.").ConfigureAwait(false);
                throw new CliUsageException($"the provider refused the authorisation: {error}.");
            }

            if (!query.TryGetValue("code", out var code) || string.IsNullOrEmpty(code))
            {
                await RespondAsync(context, HttpStatusCode.BadRequest, "The callback carried no authorisation code.").ConfigureAwait(false);
                continue;
            }

            await RespondAsync(context, HttpStatusCode.OK, "ps-ps is authorised. You can close this tab.").ConfigureAwait(false);
            return code;
        }
    }

    public void Dispose() => _listener.Close();

    /// <summary>Asks the OS for a free loopback port by binding one and letting go again. There is a window
    /// in which something else could take it, which is why the listener is started immediately afterwards;
    /// <see cref="HttpListener"/> itself cannot bind port 0.</summary>
    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    /// <summary>Compares in time independent of where the two differ: the state is the only thing standing
    /// between this listener and a callback forged by another process on the same machine.</summary>
    private static bool CryptographicEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            var (name, value) = separator < 0 ? (pair, "") : (pair[..separator], pair[(separator + 1)..]);
            values[Uri.UnescapeDataString(name)] = Uri.UnescapeDataString(value.Replace('+', ' '));
        }

        return values;
    }

    /// <summary>Answers the browser with a page of fixed text. Nothing the provider sent is echoed into it —
    /// the redirect's own query is attacker-influenced, and this page is rendered in a browser.</summary>
    private static async Task RespondAsync(HttpListenerContext context, HttpStatusCode status, string message)
    {
        var body = Encoding.UTF8.GetBytes(
            $"""
            <!doctype html><html lang="en"><head><meta charset="utf-8"><title>ps-ps</title></head>
            <body style="font-family:system-ui,sans-serif;margin:4rem"><p>{message}</p></body></html>
            """);

        var response = context.Response;
        response.StatusCode = (int)status;
        response.ContentType = "text/html; charset=utf-8";
        response.ContentLength64 = body.Length;

        await response.OutputStream.WriteAsync(body).ConfigureAwait(false);
        response.Close();
    }
}

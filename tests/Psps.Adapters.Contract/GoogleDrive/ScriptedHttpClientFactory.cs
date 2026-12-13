using Google.Apis.Http;
using Psps.Adapters.Contract.Http;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Hands the Google client library — both the <c>DriveService</c> and the OAuth flow behind it —
/// a client built on the test's <see cref="ScriptedHandler"/>, while keeping every initializer the library
/// installs (the credential's <c>Authorization</c> interceptor above all). The library's own retry loop is
/// switched off here as it is in production, so one logical call is one recorded request.</summary>
/// <para>The library's <see cref="HttpClientFactory"/> seals the client it builds — <c>CreateHttpClient</c>
/// is not virtual — so the interface is implemented directly and a private subclass supplies only the
/// handler, which IS an override point. That also makes the one thing this wrapper adds explicit: the
/// library's own retry loop is switched off (<c>NumTries = 1</c>) as it is in production, so one logical call
/// is one recorded request.</para>
internal sealed class ScriptedHttpClientFactory(ScriptedHandler handler) : Google.Apis.Http.IHttpClientFactory
{
    private readonly ScriptedFactory _factory = new(handler);

    public ConfigurableHttpClient CreateHttpClient(CreateHttpClientArgs args)
    {
        var client = _factory.CreateHttpClient(args);
        client.MessageHandler.NumTries = 1;
        return client;
    }

    private sealed class ScriptedFactory(ScriptedHandler handler) : HttpClientFactory
    {
        /// <summary>The scripted handler is shared by every client the library builds, so it is wrapped
        /// rather than handed over: disposing one <c>HttpClient</c> must not tear down the script the next
        /// one needs.</summary>
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new SharedHandler(handler);
    }

    private sealed class SharedHandler(ScriptedHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
            // Deliberately not disposing InnerHandler: the script outlives this client.
        }
    }
}

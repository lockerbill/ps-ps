using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Adapters.Dropbox;
using Psps.Adapters.OneDrive;

namespace Psps.Server.Tests.Hosting;

/// <summary>The named <see cref="HttpClient"/>s the OneDrive and Dropbox adapters are built on. The default
/// <see cref="HttpClient.Timeout"/> of 100 s covers SENDING the body too, so a 150 MiB <c>files/upload</c> on
/// a 10 Mbit/s uplink (about 126 s) would be cut off, and a body-carrying request is never retried. The
/// timeout is therefore lifted; cancellation is the caller's token's job.</summary>
public sealed class ProviderHttpClientTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Theory]
    [InlineData(DropboxAdapterFactory.HttpClientName)]
    [InlineData(OneDriveAdapterFactory.HttpClientName)]
    public void A_provider_client_has_no_whole_request_timeout(string name)
    {
        using var client = _factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(name);

        client.Timeout.Should().Be(Timeout.InfiniteTimeSpan);
    }
}

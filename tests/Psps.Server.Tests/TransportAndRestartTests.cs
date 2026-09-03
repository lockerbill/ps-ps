using System.Net;
using FluentAssertions;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Transport security (FS §12.4) and server-restart durability (task-6-brief.md "Transport"/"Restart").
/// The insecure-transport and Kestrel tests build their own one-off <see cref="PspsFactory"/> instead of the
/// class's shared one, since they need non-default <see cref="PspsFactoryOptions"/>.</summary>
public sealed class TransportAndRestartTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Insecure_http_without_allow_insecure_returns_403_forbidden()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.AllowInsecure = false;
            o.CreateDefaultPartition = false;
        });

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/v1/status", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Forbidden");
    }

    [Fact]
    public async Task Restart_preserves_uploaded_file_and_bootstrap_key()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(128);
        using (await client.PutContentAsync("/vol/restart-me.bin", payload, ct: ct)) { }

        await _factory.RestartAsync();

        using var afterRestartClient = _factory.CreateClient();
        var bytes = await afterRestartClient.GetBytesAsync("/vol/restart-me.bin", ct);
        bytes.Should().Equal(payload);

        using var keysResponse = await afterRestartClient.GetAsync("/v1/auth/keys", ct);
        keysResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var keys = await keysResponse.JsonAsync(ct);
        keys.EnumerateArray().Any(k => k.GetProperty("name").GetString() == "bootstrap").Should().BeTrue();
    }

    /// <summary>Sanity-checks the <c>UseKestrel</c> option itself (a real socket, not TestServer) — the option
    /// exists for later milestones' perf tests, but nothing else in this suite exercises it.</summary>
    [Fact]
    public async Task Kestrel_factory_starts_and_serves_readyz()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.CreateDefaultPartition = false;
        });

        using var client = factory.CreateClient(token: "");
        using var response = await client.GetAsync("/readyz", ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        factory.BaseAddress.Should().StartWith("http://127.0.0.1:");
    }
}

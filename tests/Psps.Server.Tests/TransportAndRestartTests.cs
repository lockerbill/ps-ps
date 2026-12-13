using System.Net;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Transport security (FS §12.4) and server-restart durability (task-6-brief.md "Transport"/"Restart").
/// Every test here needs non-default <see cref="PspsFactoryOptions"/> (or exercises restart, which mutates
/// the factory in place), so each builds its own one-off <see cref="PspsFactory"/> rather than sharing one via
/// <c>IAsyncLifetime</c>.</summary>
public sealed class TransportAndRestartTests
{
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

    private const string Proxy = "10.20.30.40";
    private const string Stranger = "203.0.113.7";
    private const string Client = "198.51.100.23";

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    public async Task Plain_http_from_a_loopback_peer_passes(string peer)
    {
        await using var factory = await StrictFactoryAsync(trustedProxies: []);

        var context = await SendAsync(factory, peer);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData(Proxy, Proxy)]
    [InlineData(Proxy, "::ffff:" + Proxy)]
    [InlineData("::ffff:" + Proxy, Proxy)]
    public async Task Plain_http_from_a_trusted_proxy_passes_whichever_way_its_ipv4_address_is_spelled(string configured, string peer)
    {
        await using var factory = await StrictFactoryAsync(trustedProxies: [configured]);

        var context = await SendAsync(factory, peer);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Theory]
    [InlineData(Stranger)]
    [InlineData("::ffff:" + Stranger)]
    public async Task Plain_http_from_an_untrusted_peer_is_refused(string peer)
    {
        await using var factory = await StrictFactoryAsync(trustedProxies: [Proxy]);

        var context = await SendAsync(factory, peer);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    /// <summary>An untrusted peer cannot talk its way past the plain-HTTP refusal by claiming the hop before
    /// it was TLS: the decision never reads a forwarded header.</summary>
    [Fact]
    public async Task X_forwarded_proto_https_from_an_untrusted_peer_does_not_lift_the_refusal()
    {
        await using var factory = await StrictFactoryAsync(trustedProxies: [Proxy]);

        var context = await SendAsync(factory, Stranger, forwardedProto: "https", forwardedFor: Client);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    /// <summary>With the refusal out of the way (<c>server.allowInsecure</c>), what <c>UseForwardedHeaders</c>
    /// does is visible on the context the pipeline ran on: an untrusted peer's <c>X-Forwarded-Proto</c> and
    /// <c>X-Forwarded-For</c> are ignored, a trusted proxy's are applied — including when that proxy arrives
    /// as an IPv4-mapped IPv6 address, which is how a <c>[::]</c> listener sees an IPv4 hop. A loopback peer
    /// is no exception: with the trusted list naming some other address, its forwarded headers change nothing
    /// (the framework's default <c>KnownIPNetworks</c> would otherwise trust 127.0.0.0/8).</summary>
    [Theory]
    [InlineData(Stranger, false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData(Proxy, true)]
    [InlineData("::ffff:" + Proxy, true)]
    public async Task Forwarded_headers_are_honoured_only_from_a_trusted_proxy(string peer, bool honoured)
    {
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.AllowInsecure = true;
            o.CreateDefaultPartition = false;
            o.ExtraConfig["Server:TrustedProxies:0"] = Proxy;
        });

        var context = await SendAsync(factory, peer, forwardedProto: "https", forwardedFor: Client);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        if (honoured)
        {
            context.Request.Scheme.Should().Be("https");
            context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(Client));
        }
        else
        {
            context.Request.Scheme.Should().Be("http", "an untrusted peer's X-Forwarded-Proto is not honoured");
            context.Connection.RemoteIpAddress.Should().Be(IPAddress.Parse(peer), "nor is its X-Forwarded-For");
        }
    }

    private static Task<PspsFactory> StrictFactoryAsync(string[] trustedProxies) =>
        PspsFactory.CreateAsync(o =>
        {
            o.AllowInsecure = false;
            o.CreateDefaultPartition = false;
            for (var i = 0; i < trustedProxies.Length; i++)
            {
                o.ExtraConfig[$"Server:TrustedProxies:{i}"] = trustedProxies[i];
            }
        });

    private static Task<HttpContext> SendAsync(PspsFactory factory, string peer, string? forwardedProto = null, string? forwardedFor = null) =>
        factory.SendRawAsync(
            context =>
            {
                context.Request.Method = HttpMethods.Get;
                context.Request.Scheme = "http";
                context.Request.Path = "/healthz";
                context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
                if (forwardedProto is not null)
                {
                    context.Request.Headers["X-Forwarded-Proto"] = forwardedProto;
                }

                if (forwardedFor is not null)
                {
                    context.Request.Headers["X-Forwarded-For"] = forwardedFor;
                }
            },
            TestContext.Current.CancellationToken);

    [Fact]
    public async Task Restart_preserves_uploaded_file_and_bootstrap_key()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await PspsFactory.CreateAsync();

        using var client = factory.CreateClient();
        var payload = TestData.RandomBytes(128);
        using (await client.PutContentAsync("/vol/restart-me.bin", payload, ct: ct)) { }

        await factory.RestartAsync();

        using var afterRestartClient = factory.CreateClient();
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

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Hosting;

/// <summary>The response headers every ps-ps answer carries (DS §9.4, M11.7): <c>X-Content-Type-Options:
/// nosniff</c> and <c>Referrer-Policy: no-referrer</c> on REST, S3, health and error responses alike; no
/// <c>Server: Kestrel</c> anywhere (REST sends no <c>Server</c> header, S3 keeps its own <c>Server: psps</c>);
/// <c>Cache-Control: no-store</c> on a JSON error envelope; and no <c>Strict-Transport-Security</c>, which is
/// Caddy's to send (the app itself speaks plain HTTP behind it). Share responses keep their stricter set.
///
/// <para>A real Kestrel listener, not TestServer: TestServer adds no <c>Server</c> header of its own, so the
/// fact that matters most here — Kestrel's banner is gone — could not fail under it.</para></summary>
public sealed class SecurityHeadersTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o => o.UseKestrel = true);

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_rest_response_carries_the_global_headers_and_no_server_header()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/status", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertGlobalHeaders(response);
        response.Headers.Server.Should().BeEmpty("Kestrel's banner is switched off and REST sets none of its own");
    }

    [Theory]
    [InlineData("/healthz")]
    [InlineData("/readyz")]
    public async Task A_health_response_carries_the_global_headers(string path)
    {
        using var client = _factory.CreateClient(token: "");
        using var response = await client.GetAsync(path, Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        AssertGlobalHeaders(response);
        response.Headers.Server.Should().BeEmpty();
    }

    [Fact]
    public async Task An_s3_response_carries_the_global_headers_and_only_its_own_server_header()
    {
        using var client = _factory.CreateClient(token: "");
        using var response = await client.GetAsync("/", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden, "an unsigned S3 request is AccessDenied");
        AssertGlobalHeaders(response);
        response.Headers.GetValues("Server").Should().Equal(["psps"], "S3 keeps Server: psps and Kestrel adds nothing");
    }

    [Fact]
    public async Task A_json_error_envelope_carries_the_global_headers_and_no_store()
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync(HttpExtensions.StatUri("/vol/never-there.bin"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(response, Ct)).Code.Should().Be("NotFound");
        AssertGlobalHeaders(response);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
        response.Headers.Server.Should().BeEmpty();
    }

    [Fact]
    public async Task An_unauthenticated_rest_request_carries_the_global_headers_and_no_store()
    {
        using var client = _factory.CreateClient(token: "");
        using var response = await client.GetAsync("/v1/status", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        AssertGlobalHeaders(response);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    /// <summary>The plain-HTTP refusal is written before the exception handler — and before routing — so it
    /// proves the headers are put on by something that wraps the whole pipeline. TestServer (no peer
    /// address) is what makes the refusal happen from this process.</summary>
    [Fact]
    public async Task The_plain_http_refusal_carries_the_global_headers_and_no_store()
    {
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.AllowInsecure = false;
            o.CreateDefaultPartition = false;
        });

        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/v1/status", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        AssertGlobalHeaders(response);
        response.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    /// <summary>The share route's stricter set survives on every status it can answer with: the 200, a 404
    /// for a token that does not exist, a 401 for a password-protected share asked without its password, and
    /// the rate limiter's 429 (written by <c>OnRejected</c>, before any endpoint filter could run). One
    /// factory of its own, because the per-IP limit is process state.</summary>
    [Fact]
    public async Task Share_responses_keep_their_stricter_headers_on_every_status()
    {
        await using var factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.ExtraConfig["Server:PublicUrl"] = "https://files.example";
            o.ExtraConfig["Share:RateLimitPerMinute"] = "3";
        });

        using var admin = factory.CreateClient();
        using (var upload = await admin.PutContentAsync("/vol/shared.bin", TestData.RandomBytes(32), ct: Ct))
        {
            upload.IsSuccessStatusCode.Should().BeTrue();
        }

        var open = await CreateShareAsync(admin, "/vol/shared.bin", password: null);
        var locked = await CreateShareAsync(admin, "/vol/shared.bin", password: "correct horse");
        using var anonymous = factory.CreateClient(token: "");

        using (var ok = await anonymous.GetAsync(open, Ct))
        {
            ok.StatusCode.Should().Be(HttpStatusCode.OK);
            AssertShareHeaders(ok);
        }

        using (var notFound = await anonymous.GetAsync("/s/nosuchtokenatall", Ct))
        {
            notFound.StatusCode.Should().Be(HttpStatusCode.NotFound);
            AssertShareHeaders(notFound);
            notFound.Headers.CacheControl?.NoStore.Should().BeTrue();
        }

        using (var unauthorized = await anonymous.GetAsync(locked, Ct))
        {
            unauthorized.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            AssertShareHeaders(unauthorized);
        }

        using var limited = await anonymous.GetAsync(open, Ct);
        limited.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        AssertShareHeaders(limited);
        limited.Headers.CacheControl?.NoStore.Should().BeTrue();
    }

    private static void AssertGlobalHeaders(HttpResponseMessage response)
    {
        response.Header("X-Content-Type-Options").Should().Be("nosniff");
        response.Header("Referrer-Policy").Should().Be("no-referrer");
        response.Header("Strict-Transport-Security").Should().BeNull("HSTS is Caddy's; the app speaks plain HTTP");
    }

    private static void AssertShareHeaders(HttpResponseMessage response)
    {
        AssertGlobalHeaders(response);
        response.Header("Content-Security-Policy").Should().Be("sandbox");
        response.Header("Content-Disposition").Should().StartWith("attachment");
        response.Headers.Server.Should().BeEmpty();
    }

    private static async Task<string> CreateShareAsync(HttpClient admin, string path, string? password)
    {
        using var response = await admin.PostAsJsonAsync(
            "/v1/shares",
            new { path, expiresIn = "P7D", password },
            PspsJsonOptions.Web,
            Ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));

        var url = (await response.JsonAsync(Ct)).GetProperty("url").GetString()!;
        return new Uri(url).PathAndQuery;
    }
}

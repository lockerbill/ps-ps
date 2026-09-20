using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>DS §9.4: the public share route is rate-limited per client IP (<c>share.rateLimitPerMinute</c>)
/// and per token, and nothing else on the server is. Each fact runs its own server because the limits are
/// configuration and the windows are process state.</summary>
public sealed class ShareRateLimitTests
{
    private const string FilePath = "/vol/limited.bin";
    private const string SecondFilePath = "/vol/limited-2.bin";

    private static readonly byte[] Payload = TestData.RandomBytes(64);

    [Fact]
    public async Task A_fourth_request_in_a_minute_is_429_with_the_error_envelope_and_the_security_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await StartAsync(perIpPerMinute: 3);
        var url = await CreateShareAsync(factory, FilePath, ct);
        using var anonymous = factory.CreateClient("");

        for (var i = 0; i < 3; i++)
        {
            using var allowed = await anonymous.GetAsync(url, ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, $"request {i + 1} of 3 is within the limit");
        }

        using var rejected = await anonymous.GetAsync(url, ct);

        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var envelope = await Envelope.ReadAsync(rejected, ct);
        envelope.Code.Should().Be("RateLimited");
        envelope.RequestId.Should().NotBeNullOrEmpty();
        rejected.Header("X-Request-Id").Should().Be(envelope.RequestId);

        var retryAfter = int.Parse(rejected.Header("Retry-After")!, CultureInfo.InvariantCulture);
        retryAfter.Should().BeInRange(1, 60);

        rejected.Header("X-Content-Type-Options").Should().Be("nosniff");
        rejected.Header("Content-Security-Policy").Should().Be("sandbox");
    }

    [Fact]
    public async Task A_head_counts_against_the_ip_limit_too()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await StartAsync(perIpPerMinute: 3);
        var url = await CreateShareAsync(factory, FilePath, ct);
        using var anonymous = factory.CreateClient("");

        for (var i = 0; i < 3; i++)
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var allowed = await anonymous.SendAsync(head, ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var rejected = await anonymous.GetAsync(url, ct);
        rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    /// <summary>The limiter keys off the share route's own endpoint metadata, not a path prefix, so the
    /// authenticated REST surface keeps its own (unlimited) behaviour however hard the share route is being
    /// hit from the same address.</summary>
    [Fact]
    public async Task The_rest_surface_is_not_limited_by_the_share_limit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await StartAsync(perIpPerMinute: 3);
        var url = await CreateShareAsync(factory, FilePath, ct);

        // Spend the share budget and confirm it IS spent — otherwise the REST assertions below would pass
        // just as happily against a limiter that was never switched on.
        using var anonymous = factory.CreateClient("");
        for (var i = 0; i < 3; i++)
        {
            using (await anonymous.GetAsync(url, ct)) { }
        }

        using (var exhausted = await anonymous.GetAsync(url, ct))
        {
            exhausted.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the share limit is in force for this address");
        }

        using var authenticated = factory.CreateClient();
        for (var i = 0; i < 6; i++)
        {
            using var response = await authenticated.GetAsync(HttpExtensions.ContentUri(FilePath), ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK, "the REST download is not the share route");
        }
    }

    /// <summary>Under <c>TestServer</c> there is no connection, so <c>RemoteIpAddress</c> is null and every
    /// client keys to the same <c>ip:unknown</c> partition. This fact therefore proves that the two tokens
    /// draw on ONE shared budget rather than one each — not that the budget is partitioned by address. The
    /// partitioning itself is <c>ShareRateLimiting.PerAddress</c>, read there.</summary>
    [Fact]
    public async Task Two_tokens_from_one_address_share_one_ip_budget()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await StartAsync(perIpPerMinute: 3);
        var first = await CreateShareAsync(factory, FilePath, ct);
        var second = await CreateShareAsync(factory, SecondFilePath, ct);
        using var anonymous = factory.CreateClient("");

        using (var a = await anonymous.GetAsync(first, ct))
        {
            a.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var b = await anonymous.GetAsync(second, ct))
        {
            b.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var c = await anonymous.GetAsync(first, ct))
        {
            c.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var fourth = await anonymous.GetAsync(second, ct);
        fourth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests, "the budget is the address's, not the token's");
    }

    /// <summary>A token has a budget of its own on top of the address's: one leaked link cannot spend a
    /// generous per-IP allowance by itself.</summary>
    [Fact]
    public async Task A_token_is_limited_to_ten_requests_a_minute_of_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var factory = await StartAsync(perIpPerMinute: 100);
        var first = await CreateShareAsync(factory, FilePath, ct);
        var second = await CreateShareAsync(factory, SecondFilePath, ct);
        using var anonymous = factory.CreateClient("");

        for (var i = 0; i < 10; i++)
        {
            using var allowed = await anonymous.GetAsync(first, ct);
            allowed.StatusCode.Should().Be(HttpStatusCode.OK, $"request {i + 1} of 10 is within the token's limit");
        }

        using (var rejected = await anonymous.GetAsync(first, ct))
        {
            rejected.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        }

        using var other = await anonymous.GetAsync(second, ct);
        other.StatusCode.Should().Be(HttpStatusCode.OK, "another token has a budget of its own");
    }

    private static async Task<PspsFactory> StartAsync(int perIpPerMinute)
    {
        var factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = "https://files.example";
            o.ExtraConfig["Share:RateLimitPerMinute"] = perIpPerMinute.ToString(CultureInfo.InvariantCulture);
        });

        using var client = factory.CreateClient();
        foreach (var path in new[] { FilePath, SecondFilePath })
        {
            using var upload = await client.PutContentAsync(path, Payload);
            upload.IsSuccessStatusCode.Should().BeTrue();
        }

        return factory;
    }

    /// <summary>Creates a share over <paramref name="path"/> and returns the path portion of its URL.</summary>
    private static async Task<string> CreateShareAsync(PspsFactory factory, string path, CancellationToken ct)
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsync("/v1/shares", new { path, expiresIn = "P7D" }, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var url = (await response.JsonAsync(ct)).GetProperty("url").GetString()!;
        return new Uri(url).PathAndQuery;
    }
}

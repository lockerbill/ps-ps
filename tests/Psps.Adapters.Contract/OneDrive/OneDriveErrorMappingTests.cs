using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Polly.CircuitBreaker;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Every Graph failure the adapter can meet, mapped to the <see cref="StorageException"/> taxonomy
/// (DS §5.4). Graph says WHY it refused in <c>error.code</c>, and the code matters more than the status, so
/// the theory below drives the real <see cref="HttpResponseMessage"/> a scripted provider would send rather
/// than a hand-made exception.</summary>
public sealed class OneDriveErrorMappingTests
{
    public static TheoryData<int, string?, int?, Type, bool> Responses => new()
    {
        // status, error.code, Retry-After seconds, expected exception, retryable
        { 401, "unauthenticated", null, typeof(StorageAuthException), false },
        { 401, "invalidAuthenticationToken", null, typeof(StorageAuthException), false },
        { 403, "accessDenied", null, typeof(StorageAuthException), false },
        { 404, "itemNotFound", null, typeof(StorageNotFoundException), false },
        { 409, "nameAlreadyExists", null, typeof(StorageConflictException), false },
        { 423, "resourceLocked", null, typeof(StorageConflictException), false },
        { 429, "activityLimitReached", 7, typeof(StorageRateLimitedException), true },
        { 503, "serviceNotAvailable", 13, typeof(StorageUnavailableException), true },
        { 507, "insufficientQuota", null, typeof(StorageQuotaExceededException), false },
        { 507, "quotaLimitReached", null, typeof(StorageQuotaExceededException), false },
        { 500, null, null, typeof(StorageUnavailableException), true },
        { 502, null, null, typeof(StorageUnavailableException), true },
        { 400, "invalidRequest", null, typeof(StorageException), false },
    };

    [Theory]
    [MemberData(nameof(Responses))]
    public async Task A_graph_error_maps_to_its_subtype(int status, string? code, int? retryAfter, Type expected, bool retryable)
    {
        using var response = OneDriveTestClient.GraphError((HttpStatusCode)status, code, "refused", retryAfter);

        var mapped = await OneDriveErrors.FromResponseAsync(response, "stat object", CancellationToken.None);

        mapped.GetType().Should().Be(expected);
        mapped.Provider.Should().Be("onedrive");
        mapped.ProviderStatus.Should().Be(status);
        mapped.ProviderMessage.Should().Be("refused");
        mapped.Message.Should().Contain("stat object");
        OneDriveErrors.IsRetryable(mapped).Should().Be(retryable);
        mapped.Data.Contains(OneDriveErrors.PermanentAuthKey).Should().BeFalse();
    }

    /// <summary>Graph tells a throttled caller exactly how long to wait, and that number beats any ladder the
    /// adapter could invent. It rides on the exception so the pipeline's delay generator can read it back
    /// (DS §7.4).</summary>
    [Theory]
    [InlineData(429, "activityLimitReached", 7)]
    [InlineData(503, "serviceNotAvailable", 13)]
    public async Task A_retry_after_rides_on_the_mapped_exception(int status, string code, int seconds)
    {
        using var response = OneDriveTestClient.GraphError((HttpStatusCode)status, code, "slow down", seconds);

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Data[OneDriveErrors.RetryAfterKey].Should().Be(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public async Task A_response_without_a_retry_after_carries_none()
    {
        using var response = OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable");

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Data.Contains(OneDriveErrors.RetryAfterKey).Should().BeFalse();
    }

    /// <summary>Graph also spells <c>Retry-After</c> as an HTTP date. Both forms mean the same thing to the
    /// pipeline.</summary>
    [Fact]
    public async Task A_retry_after_given_as_a_date_is_read_too()
    {
        using var response = OneDriveTestClient.GraphError(HttpStatusCode.TooManyRequests, "activityLimitReached");
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddSeconds(30));

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Data[OneDriveErrors.RetryAfterKey].Should().BeOfType<TimeSpan>()
            .Which.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    /// <summary>A 404 against an ORDINARY resource means "no such item"; against an upload session URL it
    /// means the session itself is gone, which nobody can resume (DS §6.2).</summary>
    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task A_missing_upload_session_is_lost_rather_than_not_found(int status)
    {
        using var response = OneDriveTestClient.GraphError((HttpStatusCode)status, "itemNotFound", "no session");

        var mapped = await OneDriveErrors.FromSessionResponseAsync(response, "write part", CancellationToken.None);

        mapped.Should().BeOfType<StorageSessionLostException>();
        mapped.ProviderStatus.Should().Be(status);
    }

    [Fact]
    public async Task A_session_failure_that_is_not_a_404_maps_as_usual()
    {
        using var response = OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable");

        var mapped = await OneDriveErrors.FromSessionResponseAsync(response, "write part", CancellationToken.None);

        mapped.Should().BeOfType<StorageUnavailableException>();
    }

    /// <summary>A socket that never reached Graph: no status, no body, and retryable — the request may never
    /// have happened at all.</summary>
    [Fact]
    public void A_transport_failure_is_unavailable_with_no_status()
    {
        var mapped = OneDriveErrors.Map(new HttpRequestException("connection refused", new SocketException(10061)), "open object");

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.ProviderStatus.Should().BeNull();
        OneDriveErrors.IsRetryable(mapped).Should().BeTrue();
    }

    /// <summary>A 200 whose body is not Graph's JSON — a captive portal, a proxy error page. The request
    /// happened and the answer was unusable, so it is a plain failure rather than an outage: there is
    /// nothing a second attempt would send differently.</summary>
    [Fact]
    public void An_unreadable_success_body_is_a_plain_failure()
    {
        var mapped = OneDriveErrors.Map(new JsonException("'<' is an invalid start of a value."), "stat object");

        mapped.GetType().Should().Be(typeof(StorageException));
        mapped.Message.Should().Contain("could not be read");
        OneDriveErrors.IsRetryable(mapped).Should().BeFalse();
    }

    /// <summary>A refused refresh token is an auth failure like any other — but <c>invalid_grant</c> is the
    /// one no retry and no later sample can fix, so it is marked permanent and Core says "re-authorise"
    /// rather than "try again later" (FS §4.3).</summary>
    [Fact]
    public void An_invalid_grant_is_a_permanent_auth_failure()
    {
        var mapped = OneDriveErrors.Map(
            new RefreshTokenRefusedException("invalid_grant", "AADSTS70000: the refresh token has expired", 400),
            "refresh the access token");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.ProviderStatus.Should().Be(400);
        mapped.Data[OneDriveErrors.PermanentAuthKey].Should().Be(true);
        OneDriveErrors.IsRetryable(mapped).Should().BeFalse("no number of attempts revives a revoked grant");
    }

    [Fact]
    public void Another_token_refusal_is_an_auth_failure_that_is_not_permanent()
    {
        var mapped = OneDriveErrors.Map(
            new RefreshTokenRefusedException("temporarily_unavailable", "the directory is busy", 503),
            "refresh the access token");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.Data.Contains(OneDriveErrors.PermanentAuthKey).Should().BeFalse();
    }

    /// <summary>The refusal can also arrive wrapped, because the token source runs underneath whatever call
    /// needed a token.</summary>
    [Fact]
    public void A_wrapped_token_refusal_is_still_unwrapped()
    {
        var mapped = OneDriveErrors.Map(
            new InvalidOperationException("outer", new RefreshTokenRefusedException("invalid_grant", "revoked", 400)),
            "stat object");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.Data[OneDriveErrors.PermanentAuthKey].Should().Be(true);
    }

    /// <summary>Graph itself does not echo credentials, but a proxy, a captive portal or a mis-set header
    /// can. A message carrying one is dropped WHOLE: a partial redaction is a guess, and half a bearer token
    /// in a log is still more than belongs there.</summary>
    [Theory]
    [InlineData("Bearer " + OneDriveTestClient.AccessToken + " was rejected")]
    [InlineData("the Authorization header is malformed")]
    [InlineData("refresh_token=" + OneDriveTestClient.RefreshToken)]
    [InlineData("client_secret mismatch")]
    public async Task A_provider_message_carrying_a_credential_is_dropped_whole(string message)
    {
        using var response = OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "unauthenticated", message);

        var mapped = await OneDriveErrors.FromResponseAsync(response, "stat object", CancellationToken.None);

        mapped.ProviderMessage.Should().NotContain(OneDriveTestClient.AccessToken);
        mapped.ProviderMessage.Should().NotContain(OneDriveTestClient.RefreshToken);
        mapped.ProviderMessage.Should().Contain("withheld");
        mapped.ToString().Should().NotContain(OneDriveTestClient.AccessToken, "ToString() is what a logger writes");
    }

    [Fact]
    public void A_clean_message_survives()
    {
        OneDriveErrors.Scrub("the item is locked by another user").Should().Be("the item is locked by another user");
    }

    /// <summary>An open circuit is never a retry candidate: it stays open for the whole break duration, so a
    /// ladder of attempts would only burn itself out against it.</summary>
    [Fact]
    public void An_open_circuit_is_unavailable_but_not_retryable()
    {
        var mapped = OneDriveErrors.Map(new BrokenCircuitException(), "get quota");

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.Message.Should().Contain("circuit is open");
        OneDriveErrors.IsRetryable(new BrokenCircuitException()).Should().BeFalse();
    }

    [Fact]
    public void A_storage_exception_passes_through_unchanged()
    {
        var original = new StorageNotFoundException("onedrive", "gone");

        OneDriveErrors.Map(original, "stat object").Should().BeSameAs(original);
    }

    /// <summary>A body that is not Graph's envelope at all is used as the provider message verbatim — it is
    /// all the provider said.</summary>
    [Fact]
    public async Task A_non_graph_error_body_becomes_the_provider_message()
    {
        using var response = Http.Scripted.Json("<html>gateway timeout</html>", HttpStatusCode.GatewayTimeout);

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.ProviderMessage.Should().Contain("gateway timeout");
    }

    // ---- bounded error bodies (DS §7.4) -------------------------------------

    private const int Cap = 64 * 1024;

    /// <summary>A misbehaving proxy or gateway can answer with megabytes of body; mapping the failure must not
    /// buffer all of it. Here the real JSON closes well inside the cap and the rest is padding, so the read
    /// stops at the cap — proven on the STREAM itself, not just on the outcome — and the code Graph named
    /// is still read correctly.</summary>
    [Fact]
    public async Task A_huge_error_body_is_read_only_up_to_the_cap_and_still_maps_its_code()
    {
        var json = "{\"error\":{\"code\":\"activityLimitReached\",\"message\":\"refused\"}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) };

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", TimeProvider.System, Cap, CancellationToken.None);

        mapped.Should().BeOfType<StorageRateLimitedException>("the code, not just the status, decided this");
        mapped.ProviderMessage.Should().Be("refused");
        counting.BytesRead.Should().BeLessThanOrEqualTo(Cap, "the reader must never drain the whole 10 MiB body");
    }

    /// <summary>The same shape, but the closing brace falls PAST the cap: the bytes handed out are cut mid
    /// document, <c>JsonDocument.Parse</c> refuses the fragment, and the failure falls back to the status
    /// alone — a plain <see cref="StorageException"/> for a 400, not the <see cref="StorageRateLimitedException"/>
    /// the code alone would have named.</summary>
    [Fact]
    public async Task A_truncated_error_body_maps_by_status_alone()
    {
        var longMessage = new string('x', 200 * 1024);
        var json = "{\"error\":{\"code\":\"activityLimitReached\",\"message\":\"" + longMessage + "\"}}";
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) };

        var mapped = await OneDriveErrors.FromResponseAsync(response, "list objects", TimeProvider.System, Cap, CancellationToken.None);

        mapped.GetType().Should().Be(typeof(StorageException), "the code never came through; only the 400 status did");
        counting.BytesRead.Should().Be(Cap);
    }

    /// <summary>A <c>Retry-After</c> HTTP-date is computed against the INJECTED clock, not the wall clock: a
    /// "now" nowhere near the real one still produces a positive wait when the date is far enough past
    /// it.</summary>
    [Fact]
    public async Task A_retry_after_date_is_computed_against_the_injected_clock()
    {
        var fakeNow = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var response = OneDriveTestClient.GraphError(HttpStatusCode.TooManyRequests, "activityLimitReached");
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(fakeNow.AddSeconds(30));

        var mapped = await OneDriveErrors.FromResponseAsync(
            response, "list objects", new FixedTimeProvider(fakeNow), OneDriveResilienceOptions.DefaultMaxErrorBodyBytes, CancellationToken.None);

        mapped.Data[OneDriveErrors.RetryAfterKey].Should().Be(TimeSpan.FromSeconds(30));
    }

    /// <summary>End-to-end, through the REAL <see cref="HttpClient"/> over the scripted handler — not a
    /// hand-built <see cref="HttpResponseMessage"/>. This is the fact the unit-level ones above cannot stand
    /// in for: <see cref="HttpCompletionOption.ResponseContentRead"/> has <c>HttpClient</c> itself call
    /// <c>LoadIntoBufferAsync</c> on EVERY response before any of our own code ever sees it, which would
    /// silently defeat <see cref="OneDriveResilienceOptions.MaxErrorBodyBytes"/>-style bounding regardless of
    /// how carefully <c>FromResponseAsync</c> reads afterwards. Failing here means the adapter is still
    /// asking for <c>ResponseContentRead</c> somewhere on this call's path.</summary>
    [Fact]
    public async Task An_ordinary_Graph_RPC_call_reads_a_huge_error_body_only_up_to_the_cap()
    {
        var json = "{\"error\":{\"code\":\"activityLimitReached\",\"message\":\"refused\"}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/probe.bin"),
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) });

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageRateLimitedException>()).Which.ProviderMessage.Should().Be("refused");
        counting.BytesRead.Should().BeLessThanOrEqualTo(
            Cap + 128 * 1024,
            "at most the cap, plus at most one read-buffer's worth the reader had already asked for");
    }

    /// <inheritdoc cref="An_ordinary_Graph_RPC_call_reads_a_huge_error_body_only_up_to_the_cap"/>
    /// <summary>The same, for the SIMPLE PUT path — a different caller of the same fixed helper, and one
    /// whose send goes through the client's response-wait branch rather than the ordinary attempt-bound
    /// one.</summary>
    [Fact]
    public async Task A_simple_put_reads_a_huge_error_body_only_up_to_the_cap()
    {
        var json = "{\"error\":{\"code\":\"activityLimitReached\",\"message\":\"refused\"}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/ps-ps/x:/content"),
            _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) });

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("x"), new MemoryStream([1, 2, 3]), 3, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageRateLimitedException>()).Which.ProviderMessage.Should().Be("refused");
        counting.BytesRead.Should().BeLessThanOrEqualTo(Cap + 128 * 1024);
    }
}

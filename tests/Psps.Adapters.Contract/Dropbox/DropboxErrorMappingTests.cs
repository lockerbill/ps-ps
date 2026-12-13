using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Polly.CircuitBreaker;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Every Dropbox failure the adapter can meet, mapped to the <see cref="StorageException"/>
/// taxonomy (DS §5.4). Dropbox answers an endpoint-specific refusal with <c>409</c> and says WHICH refusal
/// in <c>error_summary</c> — so for a 409 the summary's tags decide, and for everything else the status
/// does.</summary>
public sealed class DropboxErrorMappingTests
{
    public static TheoryData<int, string, Type, bool> Responses => new()
    {
        // status, error_summary (without Dropbox's trailing dots), expected exception, retryable
        { 409, "path/not_found", typeof(StorageNotFoundException), false },
        { 409, "path_lookup/not_found", typeof(StorageNotFoundException), false },
        { 409, "from_lookup/not_found", typeof(StorageNotFoundException), false },
        { 409, "path/conflict/file", typeof(StorageConflictException), false },
        { 409, "path/conflict/folder", typeof(StorageConflictException), false },
        { 409, "to/conflict/file", typeof(StorageConflictException), false },
        { 409, "path/insufficient_space", typeof(StorageQuotaExceededException), false },
        { 409, "path/disallowed_name", typeof(StorageException), false },
        { 409, "path/malformed_path", typeof(StorageException), false },
        { 409, "path/too_many_write_operations", typeof(StorageRateLimitedException), true },
        { 409, "too_many_write_operations", typeof(StorageRateLimitedException), true },
        { 409, "some/tag/nobody/documented", typeof(StorageException), false },
        { 401, "expired_access_token", typeof(StorageAuthException), false },
        { 401, "invalid_access_token", typeof(StorageAuthException), false },
        { 403, "invalid_account_type/endpoint", typeof(StorageAuthException), false },
        { 429, "too_many_requests", typeof(StorageRateLimitedException), true },
        { 500, "internal_error", typeof(StorageUnavailableException), true },
        { 503, "service_unavailable", typeof(StorageUnavailableException), true },
    };

    [Theory]
    [MemberData(nameof(Responses))]
    public async Task A_dropbox_error_maps_to_its_subtype(int status, string summary, Type expected, bool retryable)
    {
        using var response = DropboxTestClient.DropboxError((HttpStatusCode)status, summary);

        var mapped = await DropboxErrors.FromResponseAsync(response, "stat object", CancellationToken.None);

        mapped.GetType().Should().Be(expected);
        mapped.Provider.Should().Be("dropbox");
        mapped.ProviderStatus.Should().Be(status);
        mapped.ProviderMessage.Should().Be(summary + "/..", "error_summary is what Dropbox said");
        mapped.Message.Should().Contain("stat object");
        DropboxErrors.IsRetryable(mapped).Should().Be(retryable);
        mapped.Data.Contains(DropboxErrors.PermanentAuthKey).Should().BeFalse();
    }

    /// <summary>The tags are parked on the exception so the one caller that must tell two 409s apart
    /// (<c>to/conflict/file</c> versus <c>to/conflict/folder</c>) never guesses from a message.</summary>
    [Fact]
    public async Task The_summary_tags_ride_on_the_mapped_exception()
    {
        using var response = DropboxTestClient.Conflict("to/conflict/folder");

        var mapped = await DropboxErrors.FromResponseAsync(response, "move object", CancellationToken.None);

        DropboxErrors.SummaryOf(mapped).Should().Be("to/conflict/folder");
        DropboxErrors.HasSummary(mapped, "to/conflict/folder").Should().BeTrue();
        DropboxErrors.HasSummary(mapped, "to/conflict").Should().BeTrue("a prefix of whole tags matches");
        DropboxErrors.HasSummary(mapped, "to/conflict/file").Should().BeFalse();
        DropboxErrors.HasSummary(mapped, "to/conf").Should().BeFalse("only whole tags match");
    }

    /// <summary>Dropbox names the wait twice on a 429 — the <c>Retry-After</c> header and
    /// <c>error.retry_after</c> in the body — and either is enough. The header wins when both are there.</summary>
    [Theory]
    [InlineData(7, null, 7)]
    [InlineData(null, 11, 11)]
    [InlineData(5, 300, 5)]
    public async Task A_retry_after_is_read_from_the_header_or_the_body(int? header, int? body, int expected)
    {
        var error = body is { } seconds
            ? "{\"reason\":{\".tag\":\"too_many_requests\"},\"retry_after\":" + seconds + "}"
            : "{\"reason\":{\".tag\":\"too_many_requests\"}}";
        using var response = DropboxTestClient.DropboxError(HttpStatusCode.TooManyRequests, "too_many_requests", error, header);

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Should().BeOfType<StorageRateLimitedException>();
        mapped.Data[DropboxErrors.RetryAfterKey].Should().Be(TimeSpan.FromSeconds(expected));
    }

    [Fact]
    public async Task A_503_with_a_retry_after_carries_it_too()
    {
        using var response = DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable", retryAfterSeconds: 13);

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Data[DropboxErrors.RetryAfterKey].Should().Be(TimeSpan.FromSeconds(13));
    }

    [Fact]
    public async Task A_response_without_a_retry_after_carries_none()
    {
        using var response = DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable");

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Data.Contains(DropboxErrors.RetryAfterKey).Should().BeFalse();
    }

    /// <summary>A 400 is Dropbox refusing the call's SHAPE, and its body is plain text rather than JSON. It
    /// is a plain failure — nothing a retry could change — and the text is all the provider said.</summary>
    [Fact]
    public async Task A_bad_request_with_a_plain_text_body_is_a_plain_failure()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent("Error in call to API function \"files/get_metadata\": bad path"),
        };

        var mapped = await DropboxErrors.FromResponseAsync(response, "stat object", CancellationToken.None);

        mapped.GetType().Should().Be(typeof(StorageException));
        mapped.ProviderStatus.Should().Be(400);
        mapped.ProviderMessage.Should().Contain("files/get_metadata");
        DropboxErrors.IsRetryable(mapped).Should().BeFalse();
    }

    [Fact]
    public void A_transport_failure_is_unavailable_with_no_status()
    {
        var mapped = DropboxErrors.Map(new HttpRequestException("connection refused", new SocketException(10061)), "open object");

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.ProviderStatus.Should().BeNull();
        DropboxErrors.IsRetryable(mapped).Should().BeTrue();
    }

    [Fact]
    public void An_unreadable_success_body_is_a_plain_failure()
    {
        var mapped = DropboxErrors.Map(new JsonException("'<' is an invalid start of a value."), "stat object");

        mapped.GetType().Should().Be(typeof(StorageException));
        mapped.Message.Should().Contain("could not be read");
        DropboxErrors.IsRetryable(mapped).Should().BeFalse();
    }

    /// <summary><c>invalid_grant</c> from the token endpoint is the refusal nothing but a new consent fixes,
    /// so it is marked permanent and Core flips the partition on the first failed sweep (FS §4.3).</summary>
    [Fact]
    public void An_invalid_grant_is_a_permanent_auth_failure()
    {
        var mapped = DropboxErrors.Map(
            new RefreshTokenRefusedException("invalid_grant", "refresh token is invalid or revoked", 400),
            "refresh the access token");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.ProviderStatus.Should().Be(400);
        mapped.Data[DropboxErrors.PermanentAuthKey].Should().Be(true);
        DropboxErrors.IsRetryable(mapped).Should().BeFalse();
    }

    [Fact]
    public void Another_token_refusal_is_an_auth_failure_that_is_not_permanent()
    {
        var mapped = DropboxErrors.Map(
            new RefreshTokenRefusedException("invalid_client", "unknown app key", 400),
            "refresh the access token");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.Data.Contains(DropboxErrors.PermanentAuthKey).Should().BeFalse();
    }

    [Fact]
    public void A_wrapped_token_refusal_is_still_unwrapped()
    {
        var mapped = DropboxErrors.Map(
            new InvalidOperationException("outer", new RefreshTokenRefusedException("invalid_grant", "revoked", 400)),
            "stat object");

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.Data[DropboxErrors.PermanentAuthKey].Should().Be(true);
    }

    /// <summary>A message carrying a credential is dropped WHOLE — including a bare Dropbox short-lived
    /// token (<c>sl.…</c>), which carries no <c>Bearer</c> in front of it.</summary>
    [Theory]
    [InlineData("Bearer " + DropboxTestClient.AccessToken + " was rejected")]
    [InlineData("token " + DropboxTestClient.AccessToken + " is expired")]
    [InlineData("token sl.u.AFdEAbCdEfGhIjKlMnOpQrStUvWxYz0123 is expired")]
    [InlineData("token sl.t.AbCdEfGhIjKlMnOpQrStUvWxYz0123 is expired")]
    [InlineData("the Authorization header is malformed")]
    [InlineData("refresh_token=" + DropboxTestClient.RefreshToken)]
    [InlineData("client_secret mismatch")]
    [InlineData("echoed: access_token=abcdef0123")]
    [InlineData("{\"access_token\": \"abcdef0123\"}")]
    public async Task A_provider_message_carrying_a_credential_is_dropped_whole(string message)
    {
        using var response = Scripted.Json(
            "{\"error_summary\":" + Scripted.Quote(message) + ",\"error\":{\".tag\":\"invalid_access_token\"}}",
            HttpStatusCode.Unauthorized);

        var mapped = await DropboxErrors.FromResponseAsync(response, "stat object", CancellationToken.None);

        mapped.Should().BeOfType<StorageAuthException>();
        mapped.ProviderMessage.Should().NotContain(DropboxTestClient.AccessToken);
        mapped.ProviderMessage.Should().NotContain(DropboxTestClient.RefreshToken);
        mapped.ProviderMessage.Should().Contain("withheld");
        mapped.ToString().Should().NotContain(DropboxTestClient.AccessToken, "ToString() is what a logger writes");
    }

    /// <summary>A bland-messaged wrapper around an inner exception that quotes a token must not carry that
    /// inner exception: <c>ToString()</c> prints the whole chain.</summary>
    [Fact]
    public void An_inner_exception_quoting_a_token_is_left_off_the_chain()
    {
        var leaky = new HttpRequestException(
            "An error occurred while sending the request.",
            new IOException("proxy said: Authorization: Bearer " + DropboxTestClient.AccessToken));

        var mapped = DropboxErrors.Map(leaky, "open object");

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.InnerException.Should().BeNull();
        mapped.ToString().Should().NotContain(DropboxTestClient.AccessToken);
    }

    [Theory]
    [InlineData("path/not_found/..")]
    [InlineData("the ssl. handshake failed")]
    public void A_clean_message_survives(string message)
    {
        DropboxErrors.Scrub(message).Should().Be(message);
    }

    [Fact]
    public void An_open_circuit_is_unavailable_but_not_retryable()
    {
        var mapped = DropboxErrors.Map(new BrokenCircuitException(), "get quota");

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.Message.Should().Contain("circuit is open");
        DropboxErrors.IsRetryable(new BrokenCircuitException()).Should().BeFalse();
    }

    [Fact]
    public void A_storage_exception_passes_through_unchanged()
    {
        var original = new StorageNotFoundException("dropbox", "gone");

        DropboxErrors.Map(original, "stat object").Should().BeSameAs(original);
    }

    [Fact]
    public async Task A_non_dropbox_error_body_becomes_the_provider_message()
    {
        using var response = Scripted.Json("<html>gateway timeout</html>", HttpStatusCode.GatewayTimeout);

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", CancellationToken.None);

        mapped.Should().BeOfType<StorageUnavailableException>();
        mapped.ProviderMessage.Should().Contain("gateway timeout");
    }

    // ---- bounded error bodies (DS §7.5) -------------------------------------

    private const int Cap = 64 * 1024;

    /// <summary>A misbehaving proxy or gateway can answer with megabytes of body; mapping the failure must not
    /// buffer all of it. Here the real JSON closes well inside the cap and the rest is padding, so the read
    /// stops at the cap — proven on the STREAM itself — and the <c>error_summary</c> tag Dropbox named is
    /// still read correctly.</summary>
    [Fact]
    public async Task A_huge_error_body_is_read_only_up_to_the_cap_and_still_maps_its_tag()
    {
        var json = "{\"error_summary\":\"path/too_many_write_operations/..\",\"error\":{}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));
        using var response = new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StreamContent(counting) };

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", TimeProvider.System, Cap, CancellationToken.None);

        mapped.Should().BeOfType<StorageRateLimitedException>("the tag, not just the 409 status, decided this");
        counting.BytesRead.Should().BeLessThanOrEqualTo(Cap, "the reader must never drain the whole 10 MiB body");
    }

    /// <summary>The same shape, but the closing brace falls PAST the cap: the bytes handed out are cut mid
    /// document, <c>JsonDocument.Parse</c> refuses the fragment, no tags are read, and the failure falls back
    /// to the status alone — a plain <see cref="StorageException"/> for an untagged 409, not the
    /// <see cref="StorageRateLimitedException"/> the tag alone would have named.</summary>
    [Fact]
    public async Task A_truncated_error_body_maps_by_status_alone()
    {
        var longMessage = new string('x', 200 * 1024);
        var json = "{\"error_summary\":\"path/too_many_write_operations/..\",\"error\":{\"message\":\"" + longMessage + "\"}}";
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(json)));
        using var response = new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StreamContent(counting) };

        var mapped = await DropboxErrors.FromResponseAsync(response, "list objects", TimeProvider.System, Cap, CancellationToken.None);

        mapped.GetType().Should().Be(typeof(StorageException), "the tag never came through; only the 409 status did");
        counting.BytesRead.Should().Be(Cap);
    }

    /// <summary>A <c>Retry-After</c> HTTP-date is computed against the INJECTED clock, not the wall clock: a
    /// "now" nowhere near the real one still produces a positive wait when the date is far enough past
    /// it.</summary>
    [Fact]
    public async Task A_retry_after_date_is_computed_against_the_injected_clock()
    {
        var fakeNow = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var response = DropboxTestClient.DropboxError(HttpStatusCode.TooManyRequests, "too_many_requests");
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(fakeNow.AddSeconds(30));

        var mapped = await DropboxErrors.FromResponseAsync(
            response, "list objects", new FixedTimeProvider(fakeNow), DropboxResilienceOptions.DefaultMaxErrorBodyBytes, CancellationToken.None);

        mapped.Data[DropboxErrors.RetryAfterKey].Should().Be(TimeSpan.FromSeconds(30));
    }

    /// <summary>End-to-end, through the REAL <see cref="HttpClient"/> over the scripted handler — not a
    /// hand-built <see cref="HttpResponseMessage"/>. This is the fact the unit-level ones above cannot stand
    /// in for: <see cref="HttpCompletionOption.ResponseContentRead"/> has <c>HttpClient</c> itself call
    /// <c>LoadIntoBufferAsync</c> on EVERY response before any of our own code ever sees it, which would
    /// silently defeat <see cref="DropboxResilienceOptions.MaxErrorBodyBytes"/>-style bounding regardless of
    /// how carefully <c>FromResponseAsync</c> reads afterwards. Failing here means the adapter is still
    /// asking for <c>ResponseContentRead</c> somewhere on this call's path.</summary>
    [Fact]
    public async Task An_ordinary_RPC_call_reads_a_huge_error_body_only_up_to_the_cap()
    {
        var json = "{\"error_summary\":\"path/too_many_write_operations/..\",\"error\":{}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata"),
            _ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StreamContent(counting) });

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("probe.bin"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageRateLimitedException>();
        counting.BytesRead.Should().BeLessThanOrEqualTo(
            Cap + 128 * 1024,
            "at most the cap, plus at most one read-buffer's worth the reader had already asked for");
    }

    /// <inheritdoc cref="An_ordinary_RPC_call_reads_a_huge_error_body_only_up_to_the_cap"/>
    /// <summary>The same, for the <c>files/upload</c> path — a different caller of the same fixed
    /// helper.</summary>
    [Fact]
    public async Task An_upload_reads_a_huge_error_body_only_up_to_the_cap()
    {
        var json = "{\"error_summary\":\"path/too_many_write_operations/..\",\"error\":{}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StreamContent(counting) });

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("x"), new MemoryStream([1, 2, 3]), 3, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageRateLimitedException>();
        counting.BytesRead.Should().BeLessThanOrEqualTo(Cap + 128 * 1024);
    }
}

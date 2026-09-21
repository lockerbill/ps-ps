using System.Linq;
using System.Net;
using System.Text;
using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Auth;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Auth;

/// <summary>The RFC 6749 §6 refresh-token dance shared by every M10 adapter that speaks a bare Bearer-token
/// API (OneDrive, Dropbox). A <see cref="ScriptedTokenHandler"/> stands in for the token endpoint so a test
/// can assert on exactly what went over the wire, the way the adapter contract suites do for their own
/// providers.</summary>
public sealed class RefreshTokenSourceTests
{
    private static readonly Uri TokenEndpoint = new("https://token.example/oauth2/token");

    [Fact]
    public async Task First_call_posts_the_refresh_grant_with_the_client_id_and_no_secret_when_none_was_given()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 3600);
        using var source = NewSource(handler, clientSecret: null);

        var token = await source.GetAccessTokenAsync(ct);

        token.Should().Be("at-1");
        handler.Requests.Should().ContainSingle();
        var body = handler.Requests[0];
        body.Should().Contain("grant_type=refresh_token");
        body.Should().Contain("refresh_token=rt-1");
        body.Should().Contain("client_id=cid");
        body.Should().NotContain("client_secret");
    }

    [Fact]
    public async Task First_call_includes_the_secret_when_one_was_given()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 3600);
        using var source = NewSource(handler, clientSecret: "csecret");

        await source.GetAccessTokenAsync(ct);

        handler.Requests.Should().ContainSingle().Which.Should().Contain("client_secret=csecret");
    }

    [Fact]
    public async Task A_call_within_the_expiry_window_issues_no_new_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 3600);
        using var source = NewSource(handler, clientSecret: null);

        var first = await source.GetAccessTokenAsync(ct);
        var second = await source.GetAccessTokenAsync(ct);

        second.Should().Be(first);
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task A_call_inside_the_60_second_pre_expiry_window_refreshes()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 90);
        var clock = new FakeClock();
        using var source = NewSource(handler, clientSecret: null, clock: clock);

        await source.GetAccessTokenAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(31)); // 90 - 31 = 59s left: inside the 60s pre-expiry window.
        var second = await source.GetAccessTokenAsync(ct);

        second.Should().Be("at-2");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task Sixteen_concurrent_callers_cause_exactly_one_token_request()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 3600);
        using var source = NewSource(handler, clientSecret: null);

        var tokens = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => source.GetAccessTokenAsync(ct).AsTask()));

        tokens.Should().AllBeEquivalentTo("at-1");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Invalidate_forces_the_next_call_to_re_mint()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysIssue("at-", 3600);
        using var source = NewSource(handler, clientSecret: null);
        await source.GetAccessTokenAsync(ct);

        source.Invalidate();
        var second = await source.GetAccessTokenAsync(ct);

        second.Should().Be("at-2");
        handler.Requests.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_rotated_refresh_token_replaces_the_stored_one_for_the_next_refresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-2"));
        handler.Enqueue(Json("at-2", 3600, rotatedRefreshToken: null));
        var clock = new FakeClock();
        using var source = NewSource(handler, clientSecret: null, clock: clock);

        await source.GetAccessTokenAsync(ct);
        source.Invalidate();
        await source.GetAccessTokenAsync(ct);

        handler.Requests.Should().HaveCount(2);
        handler.Requests[0].Should().Contain("refresh_token=rt-1");
        handler.Requests[1].Should().Contain("refresh_token=rt-2");
    }

    [Fact]
    public async Task A_refusal_is_mapped_through_the_injected_mapper()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysRefuse(HttpStatusCode.BadRequest, "invalid_request", "missing parameter");
        using var source = NewSource(handler, clientSecret: null);

        var act = async () => await source.GetAccessTokenAsync(ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Should().BeOfType<StorageException>();
        thrown.Message.Should().Contain("missing parameter", "the mapper saw the refusal's error_description");
    }

    /// <summary>The permanence marker is the adapter mapper's call, not <see cref="RefreshTokenSource"/>'s —
    /// this proves the exception it hands to the mapper carries enough (the RFC 6749 §5.2 <c>error</c> code)
    /// for a mapper to make that call, the same way <c>GoogleDriveErrors</c> does for Drive's own
    /// <c>invalid_grant</c>.</summary>
    [Fact]
    public async Task An_invalid_grant_refusal_carries_enough_for_the_mapper_to_mark_it_permanent()
    {
        const string PermanentKey = "permanentAuthFailure";
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler().AlwaysRefuse(HttpStatusCode.BadRequest, "invalid_grant", "refresh token revoked");
        using var source = NewSource(handler, clientSecret: null, map: (ex, op) =>
        {
            var auth = new StorageAuthException("fake", $"{op} failed: {(ex as RefreshTokenRefusedException)?.ErrorCode}");
            if (ex is RefreshTokenRefusedException { ErrorCode: "invalid_grant" })
            {
                auth.Data[PermanentKey] = true;
            }

            return auth;
        });

        var act = async () => await source.GetAccessTokenAsync(ct);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Data.Contains(PermanentKey).Should().BeTrue();
    }

    private static RefreshTokenSource NewSource(
        ScriptedTokenHandler handler,
        string? clientSecret,
        FakeClock? clock = null,
        Func<Exception, string, StorageException>? map = null) =>
        new(
            new HttpClient(handler),
            TokenEndpoint,
            "cid",
            clientSecret,
            "rt-1",
            extraParameters: null,
            map ?? DefaultMap,
            clock ?? new FakeClock());

    private static StorageException DefaultMap(Exception ex, string operation) => new("fake", $"{operation} failed: {ex.Message}", inner: ex);

    private static string Json(string accessToken, int expiresIn, string? rotatedRefreshToken) =>
        rotatedRefreshToken is null
            ? $$"""{"access_token":"{{accessToken}}","token_type":"Bearer","expires_in":{{expiresIn}}}"""
            : $$"""{"access_token":"{{accessToken}}","token_type":"Bearer","expires_in":{{expiresIn}},"refresh_token":"{{rotatedRefreshToken}}"}""";

    /// <summary>A minimal scripted <see cref="HttpMessageHandler"/> for the token endpoint: either a queue of
    /// canned bodies (consumed one per request, the last repeating) or one fixed answer for every request.
    /// Records the raw form-encoded request body of each call, in order, for assertions.</summary>
    private sealed class ScriptedTokenHandler : HttpMessageHandler
    {
        private readonly Lock _gate = new();
        private readonly Queue<HttpResponseMessage> _queue = new();
        private Func<HttpResponseMessage>? _always;

        public List<string> Requests { get; } = [];

        /// <summary>Every real request answers with a fresh token, numbered <c>{tokenPrefix}1</c>,
        /// <c>{tokenPrefix}2</c>, … in request order — so a test can tell a cache hit (no new request, same
        /// token) apart from a genuine second refresh (a new request, the next number) without its own
        /// queue.</summary>
        public ScriptedTokenHandler AlwaysIssue(string tokenPrefix, int expiresIn)
        {
            var counter = 0;
            _always = () => JsonResponse(Json($"{tokenPrefix}{++counter}", expiresIn, null));
            return this;
        }

        public ScriptedTokenHandler AlwaysRefuse(HttpStatusCode status, string error, string description)
        {
            _always = () => JsonResponse($$"""{"error":"{{error}}","error_description":"{{description}}"}""", status);
            return this;
        }

        public void Enqueue(string json) => _queue.Enqueue(JsonResponse(json));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);

            // A genuine await, not a synchronously-completed one: the concurrency test needs the sixteen
            // calls to actually interleave rather than run to completion one at a time before the next
            // starts, which is what a fully synchronous handler would let happen even with no locking at all.
            await Task.Delay(15, cancellationToken).ConfigureAwait(false);

            lock (_gate)
            {
                Requests.Add(body);

                if (_queue.Count > 0)
                {
                    return _queue.Dequeue();
                }

                if (_always is { } always)
                {
                    return always();
                }
            }

            throw new InvalidOperationException("No scripted response for the token request.");
        }

        private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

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
    public async Task A_response_carrying_a_new_refresh_token_hands_it_to_onRotated_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-2"));
        var rotated = new List<string>();
        using var source = NewSource(handler, clientSecret: null, onRotated: (token, _) =>
        {
            rotated.Add(token);
            return Task.CompletedTask;
        });

        var token = await source.GetAccessTokenAsync(ct);
        await source.GetAccessTokenAsync(ct);

        token.Should().Be("at-1");
        rotated.Should().Equal("rt-2");
    }

    /// <summary>Only a CHANGE is a rotation: Google repeats nothing, some servers echo the token they were
    /// sent, and neither is worth a write to the index.</summary>
    [Theory]
    [InlineData("rt-1", "the response repeats the token held")]
    [InlineData(null, "the response omits refresh_token")]
    public async Task A_response_without_a_different_refresh_token_does_not_call_onRotated(string? echoed, string because)
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: echoed));
        var calls = 0;
        using var source = NewSource(handler, clientSecret: null, onRotated: (_, _) =>
        {
            calls++;
            return Task.CompletedTask;
        });

        await source.GetAccessTokenAsync(ct);

        calls.Should().Be(0, because);
    }

    /// <summary>The write-back is the index's problem, not the provider call's: a failing
    /// <c>onRotated</c> must not turn a token the provider already issued into a failed request — and the
    /// rotated token is still what the next refresh spends, because the provider may already have retired
    /// the old one.</summary>
    [Fact]
    public async Task An_onRotated_that_throws_does_not_fail_the_call_and_the_token_is_still_cached()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-2"));
        handler.Enqueue(Json("at-2", 3600, rotatedRefreshToken: null));
        using var source = NewSource(handler, clientSecret: null, onRotated: (_, _) => throw new InvalidOperationException("index locked"));

        var first = await source.GetAccessTokenAsync(ct);
        var cached = await source.GetAccessTokenAsync(ct);

        first.Should().Be("at-1");
        cached.Should().Be("at-1", "the failed write-back must not stop the access token being cached");
        handler.Requests.Should().ContainSingle();

        source.Invalidate();
        await source.GetAccessTokenAsync(ct);
        handler.Requests[1].Should().Contain("refresh_token=rt-2", "the rotated token is held in memory whatever the write-back did");
    }

    /// <summary>The same for a delegate that faults asynchronously rather than throwing on the call.</summary>
    [Fact]
    public async Task An_onRotated_that_faults_asynchronously_does_not_fail_the_call()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-2"));
        using var source = NewSource(handler, clientSecret: null, onRotated: async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("partition removed");
        });

        (await source.GetAccessTokenAsync(ct)).Should().Be("at-1");
    }

    [Fact]
    public async Task Two_sequential_rotations_are_delivered_in_order()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-A"));
        handler.Enqueue(Json("at-2", 3600, rotatedRefreshToken: "rt-B"));
        var rotated = new List<string>();
        using var source = NewSource(handler, clientSecret: null, onRotated: (token, _) =>
        {
            rotated.Add(token);
            return Task.CompletedTask;
        });

        await source.GetAccessTokenAsync(ct);
        source.Invalidate();
        await source.GetAccessTokenAsync(ct);

        rotated.Should().Equal("rt-A", "rt-B");
        handler.Requests[1].Should().Contain("refresh_token=rt-A");
    }

    /// <summary>The callback runs inside the single-flight section: a refresh arriving while it is still
    /// writing waits for it, so a slow write-back of an older rotation can never land after a newer one.
    /// Here the first write-back is held open while a forced second refresh is attempted — the second must
    /// not even reach the token endpoint until the first callback has returned.</summary>
    [Fact]
    public async Task A_refresh_waits_for_the_previous_rotation_callback_to_finish()
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new ScriptedTokenHandler();
        handler.Enqueue(Json("at-1", 3600, rotatedRefreshToken: "rt-A"));
        handler.Enqueue(Json("at-2", 3600, rotatedRefreshToken: "rt-B"));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new List<string>();
        using var source = NewSource(handler, clientSecret: null, onRotated: async (token, _) =>
        {
            lock (order)
            {
                order.Add("begin " + token);
            }

            if (token == "rt-A")
            {
                entered.TrySetResult();
                await release.Task.ConfigureAwait(false);
            }

            lock (order)
            {
                order.Add("end " + token);
            }
        });

        var first = source.GetAccessTokenAsync(ct).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        source.Invalidate();
        var second = source.GetAccessTokenAsync(ct).AsTask();
        await Task.Delay(100, ct);
        handler.Requests.Should().ContainSingle("the second refresh must wait for the first rotation's write-back");

        release.SetResult();
        await Task.WhenAll(first, second);

        order.Should().Equal("begin rt-A", "end rt-A", "begin rt-B", "end rt-B");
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
        Func<Exception, string, StorageException>? map = null,
        Func<string, CancellationToken, Task>? onRotated = null) =>
        new(
            new HttpClient(handler),
            TokenEndpoint,
            "cid",
            clientSecret,
            "rt-1",
            extraParameters: null,
            map ?? DefaultMap,
            clock ?? new FakeClock(),
            onRotated);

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

using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Psps.Core.Domain;
using Psps.Server.Api.S3;

namespace Psps.Server.Tests.S3;

/// <summary>Every refused S3 request leaves a trace (DS §13). This matters most in the cases the client
/// never sees: a failure raised after the response has started can only be reported by resetting the
/// connection, and a client that has gone away is not told anything at all — so the log line is the sole
/// record that either happened.
///
/// <para>The router is resolved out of the running server's own container and driven with a hand-built
/// <see cref="DefaultHttpContext"/>, because neither of those two conditions can be produced from the
/// outside through an <see cref="HttpClient"/>.</para></summary>
public sealed class S3RouterLoggingTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task A_refused_request_is_logged_at_warning_with_its_status_and_code()
    {
        var log = new CapturingLogger();
        var http = Request("GET", "/photos/holiday-snap.jpg");

        await RunAsync(log, http, TestContext.Current.CancellationToken);

        http.Response.StatusCode.Should().Be(403);

        var entry = log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Subject;
        entry.Message.Should().Contain("403").And.Contain("AccessDenied");
        entry.Message.Should().Contain("photos", "the bucket is safe to log");
        entry.Message.Should().NotContain("holiday-snap", "a key is user data (DS §13)");
    }

    /// <summary>Error is reserved for 5xx — a bug of ours or a provider failure. A client sending nonsense
    /// must not be able to fill the log with Errors.</summary>
    [Fact]
    public async Task A_malformed_authorization_header_is_a_warning_not_an_error()
    {
        var log = new CapturingLogger();
        var http = Request("GET", "/photos");
        http.Request.Headers.Authorization = "AWS4-HMAC-SHA256 Credential=x, SignedHeaders=host, Signature=z";

        await RunAsync(log, http, TestContext.Current.CancellationToken);

        http.Response.StatusCode.Should().Be(400);
        log.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("AuthorizationHeaderMalformed");
    }

    /// <summary>The case the review called out: the client gets a reset socket and would otherwise leave no
    /// trace at all. Two lines — the mapped error, and the abort itself.</summary>
    [Fact]
    public async Task A_failure_after_the_response_has_started_is_logged_and_the_connection_is_aborted()
    {
        var log = new CapturingLogger();
        var http = Request("GET", "/photos");
        var response = new StartedResponseFeature();
        var lifetime = new RecordingLifetimeFeature();
        http.Features.Set<IHttpResponseFeature>(response);
        http.Features.Set<IHttpResponseBodyFeature>(new StreamResponseBodyFeature(response.Written));
        http.Features.Set<IHttpRequestLifetimeFeature>(lifetime);

        await RunAsync(log, http, TestContext.Current.CancellationToken);

        lifetime.Aborted.Should().BeTrue();
        response.Written.Length.Should().Be(0, "nothing can be written once the response has started");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("AccessDenied", StringComparison.Ordinal));
        log.Entries.Should().Contain(e =>
            e.Level == LogLevel.Warning && e.Message.Contains("response already started", StringComparison.Ordinal));
    }

    /// <summary>The mapping table's "aborted request writes nothing" row: the client is gone, so there is
    /// nobody to answer — but the reason is still logged.</summary>
    [Fact]
    public async Task An_aborted_request_writes_nothing()
    {
        var log = new CapturingLogger();
        var http = Request("GET", "/photos");
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();
        http.RequestAborted = aborted.Token;

        await RunAsync(log, http, TestContext.Current.CancellationToken);

        ((MemoryStream)http.Response.Body).Length.Should().Be(0);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task A_request_that_succeeds_logs_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Ro, "quiet");
        var log = new CapturingLogger();

        using var signed = S3TestClient.Signed(_factory, HttpMethod.Get, "/", accessKeyId, secret);
        var http = Request("GET", "/");
        foreach (var header in signed.Headers)
        {
            http.Request.Headers[header.Key] = string.Join(',', header.Value);
        }

        http.Request.Host = new HostString(new Uri(_factory.BaseAddress).Authority);
        await RunAsync(log, http, ct);

        http.Response.StatusCode.Should().Be(200);
        log.Entries.Should().BeEmpty();
    }

    /// <summary>Builds the real router out of the server's container, with a logger of our own in place of
    /// the Serilog one (which writes to the console and cannot be read back).</summary>
    private async Task RunAsync(ILogger<S3Router> log, DefaultHttpContext http, CancellationToken ct)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var router = ActivatorUtilities.CreateInstance<S3Router>(scope.ServiceProvider, log);
        await router.HandleAsync(http).WaitAsync(TimeSpan.FromSeconds(30), ct);
    }

    private static DefaultHttpContext Request(string method, string path)
    {
        var http = new DefaultHttpContext { TraceIdentifier = "01TESTREQUESTID" };
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Host = new HostString("localhost");
        http.Features.Get<IHttpRequestFeature>()!.RawTarget = path;
        http.Response.Body = new MemoryStream();
        return http;
    }

    private sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

    private sealed class CapturingLogger : ILogger<S3Router>
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IReadOnlyList<LogEntry> Entries => [.. _entries];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }
    }
}

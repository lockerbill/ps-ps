using System.Net;

namespace Psps.Adapters.OneDrive;

/// <summary>A cancellation source linked to the caller's own token, whose timeout runs on the injected
/// <see cref="TimeProvider"/> rather than the wall clock, so a test can move it without a real sleep.
///
/// <para><see cref="Arm"/> is called either immediately — the ordinary attempt bound, which starts counting
/// the moment the gate exists — or once a caller-supplied request body has finished streaming, which is what
/// makes the response-wait timeout start counting only once every byte of it is on the wire rather than from
/// when the send began (DS §7.4, §7.5). Idempotent: a body content that somehow reported "sent" twice arms
/// nothing a second time.</para>
///
/// <para>The token this gate hands out is never the caller's own: when the timer fires, the CALLER's token
/// is still uncancelled, so the <see cref="OperationCanceledException"/> the send throws reaches the pipeline
/// as a provider failure rather than a passthrough cancellation, and maps to
/// <see cref="StorageUnavailableException"/> exactly as the fixed 100 s attempt timeout always
/// has.</para></summary>
internal sealed class TimedGate : IDisposable
{
    private readonly CancellationTokenSource _source;
    private readonly TimeProvider _time;
    private readonly TimeSpan _timeout;
    private ITimer? _timer;
    private bool _armed;

    public TimedGate(CancellationToken ct, TimeProvider time, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(time);

        _source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _time = time;
        _timeout = timeout;
    }

    public CancellationToken Token => _source.Token;

    /// <summary>Starts the timeout counting down from now, on <see cref="_time"/>. Safe to call more than
    /// once — a <see cref="ResponseWaitContent"/> whose <c>SerializeToStreamAsync</c> ran twice must not arm a
    /// second timer over the first.</summary>
    public void Arm()
    {
        if (_armed)
        {
            return;
        }

        _armed = true;
        _timer = _time.CreateTimer(static state => ((CancellationTokenSource)state!).Cancel(), _source, _timeout, Timeout.InfiniteTimeSpan);
    }

    /// <summary>A gate already armed — the ordinary shape for bounding a READ that follows a send whose own
    /// gate is already gone (a response fetched under <see cref="HttpCompletionOption.ResponseHeadersRead"/>
    /// must not then be read under nothing but the caller's bare token, or a huge or slow-trickling body
    /// would defeat the point of not having buffered it up front).</summary>
    public static TimedGate Armed(CancellationToken ct, TimeProvider time, TimeSpan timeout)
    {
        var gate = new TimedGate(ct, time, timeout);
        gate.Arm();
        return gate;
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _source.Dispose();
    }
}

/// <summary>Wraps a request's content so that finishing writing it to the network — never the response
/// arriving — is what starts a response-wait timer (DS §7.4, §7.5): a slow caller-supplied body is bounded
/// only by the caller's own token, and only once every byte of it is gone does the wait for an answer begin
/// to count.
///
/// <para>Delegates every read of its own shape (headers, computed length) to the wrapped content, and
/// delegates the actual write to <see cref="HttpContent.CopyToAsync(Stream, CancellationToken)"/> — the
/// public entry point <c>SerializeToStreamAsync</c>'s default plumbing itself uses — so nothing about how the
/// inner content writes itself changes; only the moment after it finishes is observed.</para></summary>
internal sealed class ResponseWaitContent : HttpContent
{
    private readonly HttpContent _inner;
    private readonly Action _onSent;

    public ResponseWaitContent(HttpContent inner, Action onSent)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(onSent);

        _inner = inner;
        _onSent = onSent;

        foreach (var header in inner.Headers)
        {
            Headers.TryAddWithoutValidation(header.Key, header.Value);
        }
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
    {
        try
        {
            await _inner.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _onSent();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _inner.Headers.ContentLength ?? -1;
        return length >= 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}

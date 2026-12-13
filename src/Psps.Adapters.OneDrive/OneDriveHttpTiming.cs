using System.Net;

namespace Psps.Adapters.OneDrive;

/// <summary>A cancellation source linked to the caller's own token, whose timeout runs on the injected
/// <see cref="TimeProvider"/> rather than the wall clock, so a test can move it without a real sleep.
///
/// <para><see cref="Arm"/> is called either immediately — the ordinary attempt bound, which starts counting
/// the moment the gate exists — or once a caller-supplied request body has been written in full, which is
/// what makes the response-wait timeout start counting only once every byte of it is on the wire rather than
/// from when the send began (DS §7.4, §7.5). A body that faults part-way arms nothing: there is no answer to
/// wait for. Idempotent: a second arm neither adds a timer nor moves the first one's deadline.</para>
///
/// <para><see cref="Arm"/> and <see cref="Dispose"/> run under one lock, because they can race — a body
/// finishing on the transport's thread while the send that owns the gate unwinds on another. An arm after
/// dispose is a no-op: a timer created then would cancel a source that is already gone, and throw on
/// whatever thread the timer fires on.</para>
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
    private readonly Lock _gate = new();
    private ITimer? _timer;
    private bool _armed;
    private bool _disposed;

    public TimedGate(TimeProvider time, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(time);

        _source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _time = time;
        _timeout = timeout;
    }

    public CancellationToken Token => _source.Token;

    /// <summary>Starts the timeout counting down from now, on <see cref="_time"/>. Safe to call more than
    /// once, and after <see cref="Dispose"/>: neither starts a second timer.</summary>
    public void Arm()
    {
        lock (_gate)
        {
            if (_armed || _disposed)
            {
                return;
            }

            _armed = true;
            _timer = _time.CreateTimer(static state => ((TimedGate)state!).Fire(), this, _timeout, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>A gate already armed — the ordinary shape for bounding a READ that follows a send whose own
    /// gate is already gone (a response fetched under <see cref="HttpCompletionOption.ResponseHeadersRead"/>
    /// must not then be read under nothing but the caller's bare token, or a huge or slow-trickling body
    /// would defeat the point of not having buffered it up front).</summary>
    public static TimedGate Armed(TimeProvider time, TimeSpan timeout, CancellationToken ct)
    {
        var gate = new TimedGate(time, timeout, ct);
        gate.Arm();
        return gate;
    }

    /// <summary>Stops the timer, then releases the source, under the same lock <see cref="Arm"/> takes, so no
    /// timer is created after the source is gone. Idempotent.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _timer?.Dispose();
            _source.Dispose();
        }
    }

    /// <summary>The timer's callback. A real timer can already be running it when <see cref="Dispose"/>
    /// stops the timer, so a gate disposed in the meantime is checked for, and a dispose that lands between
    /// that check and the cancel is the one outcome left: nobody is waiting on the token any more. The cancel
    /// itself runs outside the lock, so the token's own callbacks never run while holding it.</summary>
    private void Fire()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
        }

        try
        {
            _source.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Disposed between the check and the cancel: the send this gate bounded is already over.
        }
    }
}

/// <summary>Wraps a request's content so that finishing writing it to the network — never the response
/// arriving, and never a write that faulted part-way — is what starts a response-wait timer (DS §7.4, §7.5): a slow caller-supplied body is bounded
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
        await _inner.CopyToAsync(stream, cancellationToken).ConfigureAwait(false);

        // Only a body written in full has an answer worth waiting for. One that faulted part-way (the
        // caller's stream broke, the connection dropped) arms nothing: the fault is what surfaces, never a
        // timeout that started counting on a request the provider never received whole.
        _onSent();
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

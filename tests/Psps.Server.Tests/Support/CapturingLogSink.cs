using System.Collections.Concurrent;
using System.Globalization;
using Serilog.Core;
using Serilog.Events;

namespace Psps.Server.Tests.Support;

/// <summary>Collects what one <see cref="PspsFactory"/> host logs, so a test can assert on it. Each factory
/// owns its own instance (<see cref="PspsFactory.Logs"/>), created before the host and registered as an
/// <see cref="ILogEventSink"/> through the same configure hook that installs <c>UseTestServer()</c>.
///
/// <para>Two things in <c>PspsServer</c> make this actually isolated per host: <c>BuildApp</c> calls
/// <c>UseSerilog</c> with <c>preserveStaticLogger: true</c>, so every injected <c>ILogger&lt;T&gt;</c> binds
/// to THIS host's own pipeline rather than the mutable process-global <c>Serilog.Log.Logger</c>; and
/// <c>ConfigurePipeline</c> points <c>UseSerilogRequestLogging</c> — which, uniquely, does not use injected
/// loggers at all — at that same per-host <c>Serilog.ILogger</c> explicitly. Without both, one factory's
/// lines could land in another factory's capture, or go missing from its own because some other test built a
/// second host in the meantime. Two hosts in one process each see only their own line: see
/// <c>TrustedProxyWarningTests.Two_hosts_each_see_only_their_own_log_lines</c>.</para>
///
/// <para>Bounded, because it is on for the whole life of its factory: the oldest events are dropped past
/// <see cref="Capacity"/>. Use <see cref="Mark"/> before the code under test and <see cref="TextSince"/>
/// after it, so an assertion reads only what that test provoked.</para></summary>
public sealed class CapturingLogSink : ILogEventSink
{
    private const int Capacity = 8192;

    private readonly ConcurrentQueue<(long Sequence, LogEvent Event)> _events = new();
    private long _sequence;

    public void Emit(LogEvent logEvent)
    {
        _events.Enqueue((Interlocked.Increment(ref _sequence), logEvent));

        while (_events.Count > Capacity && _events.TryDequeue(out _))
        {
            // Drop the oldest; the queue is a rolling window, not a transcript of the whole run.
        }
    }

    /// <summary>A point in the log to read forward from.</summary>
    public long Mark() => Interlocked.Read(ref _sequence);

    /// <summary>The rendered message of every Warning-or-worse event logged after <paramref name="mark"/>, in
    /// order — for a test that has to count them, not just search for one.</summary>
    public IReadOnlyList<string> WarningsSince(long mark) =>
        [.. _events
            .Where(e => e.Sequence > mark && e.Event.Level >= LogEventLevel.Warning)
            .Select(e => e.Event.RenderMessage(CultureInfo.InvariantCulture))];

    /// <summary>The exception of every event logged after <paramref name="mark"/> that carries one, in
    /// order.</summary>
    public IReadOnlyList<Exception> ExceptionsSince(long mark) =>
        [.. _events
            .Where(e => e.Sequence > mark && e.Event.Exception is not null)
            .Select(e => e.Event.Exception!)];

    /// <summary>Everything logged after <paramref name="mark"/>, as a sink would be able to write it out:
    /// each event's rendered message, its exception (if any) and every property VALUE. A secret that reached the logger at all
    /// shows up here, whether it went into the message or rode along as a structured property that the JSON
    /// formatter would emit.</summary>
    public string TextSince(long mark)
    {
        var writer = new StringWriter(CultureInfo.InvariantCulture);

        foreach (var (sequence, logEvent) in _events)
        {
            if (sequence <= mark)
            {
                continue;
            }

            logEvent.RenderMessage(writer, CultureInfo.InvariantCulture);
            writer.WriteLine();

            // The exception too: CompactJsonFormatter writes it (as @x, message and stack) on every event that
            // carries one, so a secret inside an exception message would reach a real sink just the same.
            if (logEvent.Exception is not null)
            {
                writer.WriteLine(logEvent.Exception.ToString());
            }

            foreach (var (name, value) in logEvent.Properties)
            {
                writer.Write(name);
                writer.Write('=');
                value.Render(writer, formatProvider: CultureInfo.InvariantCulture);
                writer.WriteLine();
            }
        }

        return writer.ToString();
    }
}

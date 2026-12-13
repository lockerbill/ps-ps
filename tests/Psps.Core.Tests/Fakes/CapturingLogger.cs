using Microsoft.Extensions.Logging;

namespace Psps.Core.Tests.Fakes;

/// <summary>An <see cref="ILogger{TCategoryName}"/> that keeps what was written, so a test can assert a
/// diagnostic exists AND assert what it does not say — which is the half that matters for anything near a
/// secret: a log line is the easiest place for a token or an authorisation code to escape.</summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message)> Entries { get; } = [];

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

        // The exception is folded in: a template is scrubbed by construction, but the exception the call
        // passed alongside it is just as visible in the sink, so a test has to be able to see both.
        Entries.Add((logLevel, formatter(state, exception) + " " + (exception?.ToString() ?? "")));
    }
}

namespace Psps.Adapters.Contract.Http;

/// <summary>A <see cref="TimeProvider"/> whose "now" is fixed at construction — everything else falls back
/// to the base class. It is how a <c>Retry-After</c> HTTP-date test proves the computation reads the
/// INJECTED clock rather than the wall clock: pick a "now" nowhere near the real one, and see the mapped
/// wait follow it.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

using Psps.Core.Time;

namespace Psps.Server.Tests.Support;

/// <summary>A controllable <see cref="IClock"/> for HTTP-level tests, registered over a
/// <see cref="PspsFactory"/> through its <c>ConfigureServices</c> hook (the same seam
/// <c>JobsApiTests</c> uses to swap in a test job handler). Starts at real <see cref="DateTimeOffset.UtcNow"/>
/// so a test that never advances it still satisfies assertions made against the real clock, and
/// <see cref="Advance"/> lets one that needs a strict ordering (e.g. two timestamps that must differ) get it
/// without a real sleep.</summary>
public sealed class FakeClock(DateTimeOffset? now = null) : IClock
{
    public DateTimeOffset UtcNow { get; private set; } = now ?? DateTimeOffset.UtcNow;

    public void Advance(TimeSpan by) => UtcNow += by;
}

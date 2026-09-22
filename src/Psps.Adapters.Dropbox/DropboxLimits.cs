namespace Psps.Adapters.Dropbox;

/// <summary>The Dropbox protocol limits the adapter plans around (DS §7.5), as a record so tests can shrink
/// them: <paramref name="SingleShotMax"/> is the largest object one <c>files/upload</c> carries (above it
/// <see cref="DropboxAdapter.PutAsync"/> drives an upload session), <paramref name="AppendMax"/> the most one
/// <c>upload_session/append_v2</c> may carry, <paramref name="PageSize"/> the <c>list_folder</c> page size,
/// <paramref name="MaxListPages"/> a circuit breaker on continuation paging, and
/// <paramref name="FinishLookupAttempts"/>/<paramref name="FinishLookupDelay"/> how patiently a retried
/// <c>finish</c> that met a closed session looks for the file the lost first attempt committed (the delay
/// doubles between lookups).</summary>
internal sealed record DropboxLimits(
    long SingleShotMax,
    long AppendMax,
    int PageSize,
    int MaxListPages,
    int FinishLookupAttempts = 3,
    TimeSpan? FinishLookupDelay = null)
{
    /// <summary>The first wait between finish lookups when <see cref="FinishLookupDelay"/> is not set: 10 s,
    /// then 20 s — about half a minute in all for a freshly committed file to become visible.</summary>
    public static readonly TimeSpan DefaultFinishLookupDelay = TimeSpan.FromSeconds(10);

    public TimeSpan EffectiveFinishLookupDelay => FinishLookupDelay ?? DefaultFinishLookupDelay;

    /// <summary>150 MiB single request and 150 MiB appends (Dropbox's documented ceiling for both), 2 000
    /// entries a page (Dropbox's maximum <c>limit</c>), and at most 10 000 continuations per listing.
    ///
    /// <para>That last number is a circuit breaker, not a policy: 10 000 pages of 2 000 is twenty million
    /// entries in ONE listing — recursive listings included — so a real account cannot reach it, and a
    /// paging loop that does not terminate becomes a failure the caller hears about rather than one this
    /// process spins on for ever.</para></summary>
    public static readonly DropboxLimits Default = new(
        SingleShotMax: 150L << 20,
        AppendMax: 150L << 20,
        PageSize: 2000,
        MaxListPages: 10_000);
}

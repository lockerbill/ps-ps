namespace Psps.Adapters.OneDrive;

/// <summary>The Microsoft Graph protocol limits the adapter has to plan around (DS §7.4), as a record so
/// tests can shrink them: <paramref name="SimpleMax"/> is the largest object a single
/// <c>PUT …:/content</c> carries (above it <see cref="OneDriveAdapter.PutAsync"/> drives an upload
/// session), <paramref name="FragmentAlignment"/> the 320 KiB boundary every non-final fragment must be a
/// multiple of, <paramref name="FragmentSize"/> the fragment size the adapter actually sends,
/// <paramref name="PageSize"/> the <c>children</c> page size, and
/// <paramref name="CopyPollInterval"/>/<paramref name="CopyPollAttempts"/> the budget an asynchronous copy's
/// monitor URL is polled with — Graph's copy is the one operation that answers <c>202</c> and finishes
/// later.</summary>
internal sealed record OneDriveLimits(
    long SimpleMax,
    long FragmentAlignment,
    long FragmentSize,
    int PageSize,
    TimeSpan CopyPollInterval,
    int CopyPollAttempts,
    int MaxListPages)
{
    /// <summary>What a blob is stored as when the caller declared no content type.</summary>
    public const string DefaultFileMime = "application/octet-stream";

    /// <summary>4 MiB simple put, 320 KiB fragment grid, 10 MiB fragments, 200 children a page, two minutes
    /// of one-second polls for a server-side copy, and at most 10 000 <c>@odata.nextLink</c> hops per
    /// folder.
    ///
    /// <para>That last number is a circuit breaker, not a policy: 10 000 pages of 200 is two million
    /// children of ONE folder, where OneDrive's own documented ceiling is 100 000 — so a real drive cannot
    /// reach it, and a paging loop that does not terminate (a Graph bug, a proxy rewriting the link) becomes
    /// a failure the caller is told about rather than one this process spins on for ever.</para></summary>
    public static readonly OneDriveLimits Default = new(
        SimpleMax: 4L << 20,
        FragmentAlignment: 320L << 10,
        FragmentSize: 10L << 20,
        PageSize: 200,
        CopyPollInterval: TimeSpan.FromSeconds(1),
        CopyPollAttempts: 120,
        MaxListPages: 10_000);
}

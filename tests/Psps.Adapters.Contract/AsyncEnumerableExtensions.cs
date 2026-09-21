namespace Psps.Adapters.Contract;

/// <summary>Drains an <see cref="IAsyncEnumerable{T}"/> into a list, so a listing assertion reads as one
/// expression. Written out rather than taken from <c>System.Linq.AsyncEnumerable</c> because xUnit's
/// analyser (xUnit1051) insists a call with an optional <see cref="CancellationToken"/> pass one, and an
/// adapter's <c>ListAsync</c> has already been handed the token that matters.
///
/// <para>Lives in the suite's root namespace so every provider's listing tests find it without a using —
/// it started in the Drive suite and every adapter that followed wanted it.</para></summary>
internal static class AsyncEnumerableExtensions
{
    public static async Task<List<T>> ToListAsync<T>(this IAsyncEnumerable<T> source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var items = new List<T>();
        await foreach (var item in source.ConfigureAwait(false))
        {
            items.Add(item);
        }

        return items;
    }
}

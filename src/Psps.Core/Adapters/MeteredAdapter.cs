using System.Runtime.CompilerServices;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Core.Adapters;

/// <summary>Counts every adapter call as <c>psps_provider_requests_total{provider,partition,outcome}</c>
/// (DS §13). A pass-through decorator the <see cref="AdapterRegistry"/> puts directly around the instance the
/// factory built, INSIDE the <see cref="LeasedAdapter"/>: a call that the lease answers without reaching the
/// adapter (an empty-folder delete that timed out waiting for its folder) is not a provider request, so it is
/// not counted.
///
/// <para>One call is one request, however many HTTP round trips the adapter's own retry pipeline spent on
/// it: this is what the partition answered Core, not a wire trace. The outcome is read off the exception
/// type and the caller's token (<see cref="OutcomeOf"/>). A listing is one request whose outcome is known
/// when the enumeration ends — one <c>ok</c> when its consumer stops early, since the provider answered every
/// page it was asked for; a download is the <see cref="OpenReadAsync"/> call that opened it; an upload session's
/// <c>WritePartAsync</c>, <c>CompleteAsync</c> and <c>AbortAsync</c> each count.</para>
///
/// <para>The labels are the partition's provider KIND and its NAME — both operator-chosen, both bounded —
/// and never anything about the object: no path, no ref.</para></summary>
internal sealed class MeteredAdapter(IStorageAdapter inner, IPspsMetrics metrics, string provider, string partition) : IStorageAdapter
{
    public AdapterCapabilities Capabilities => inner.Capabilities;

    /// <summary>The <see cref="PspsMetricValues"/> outcome of a call that ended with <paramref name="error"/>
    /// (null when it returned), or null when the call must not be counted at all. A not-found is an answer,
    /// not a failure — Core asks "is it there?" all the time. A cancellation is uncounted only when the
    /// caller asked for it (<paramref name="callerCancelled"/>): the caller gave up and the provider never
    /// answered. Any other cancellation is the adapter's own timeout — an <c>HttpClient</c> timeout surfaces
    /// as a <see cref="TaskCanceledException"/> while the caller's token is live — and a provider that does
    /// not answer in time is <c>unavailable</c> (ADR-0033).</summary>
    internal static string? OutcomeOf(Exception? error, bool callerCancelled) => error switch
    {
        null => PspsMetricValues.Ok,
        OperationCanceledException when callerCancelled => null,
        OperationCanceledException => PspsMetricValues.Unavailable,
        StorageNotFoundException => PspsMetricValues.Ok,
        StorageRateLimitedException => PspsMetricValues.Throttled,
        StorageUnavailableException => PspsMetricValues.Unavailable,
        _ => PspsMetricValues.Error,
    };

    public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => MeterAsync(() => inner.CheckHealthAsync(ct), ct);

    public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => MeterAsync(() => inner.GetQuotaAsync(ct), ct);

    public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) => MeterAsync(() => inner.StatAsync(path, ct), ct);

    public async IAsyncEnumerable<ObjectInfo> ListAsync(
        ProviderPath prefix,
        bool recursive,
        [EnumeratorCancellation] CancellationToken ct)
    {
        Exception? failure = null;
        var enumerator = inner.ListAsync(prefix, recursive, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                ObjectInfo item;
                try
                {
                    if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    {
                        break;
                    }

                    item = enumerator.Current;
                }
                catch (Exception ex)
                {
                    failure = ex;
                    throw;
                }

                yield return item;
            }
        }
        finally
        {
            await enumerator.DisposeAsync().ConfigureAwait(false);
            Record(failure, ct);
        }
    }

    public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
        MeterAsync(() => inner.OpenReadAsync(@ref, range, ct), ct);

    public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
        MeterAsync(() => inner.PutAsync(path, content, length, options, ct), ct);

    public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
        new MeteredSession(await MeterAsync(() => inner.BeginUploadAsync(path, totalLength, options, ct), ct).ConfigureAwait(false), this);

    public async Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
        new MeteredSession(await MeterAsync(() => inner.ResumeUploadAsync(serializedState, ct), ct).ConfigureAwait(false), this);

    public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
        MeterAsync(() => inner.MoveAsync(@ref, to, ct), ct);

    public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
        MeterAsync(() => inner.CopyAsync(@ref, to, ct), ct);

    public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => MeterAsync(() => inner.DeleteAsync(@ref, ct), ct);

    public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => MeterAsync(() => inner.EnsureFolderAsync(folder, ct), ct);

    public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct) =>
        MeterAsync(() => inner.DeleteFolderIfEmptyAsync(folder, ct), ct);

    public ValueTask DisposeAsync() => inner.DisposeAsync();

    /// <summary>Counts <paramref name="call"/> once it ends. <paramref name="ct"/> is the CALLER's token,
    /// the one <paramref name="call"/> was given: it decides whether a cancellation was asked for.</summary>
    private async Task<T> MeterAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            var result = await call().ConfigureAwait(false);
            Record(null, ct);
            return result;
        }
        catch (Exception ex)
        {
            Record(ex, ct);
            throw;
        }
    }

    private async Task MeterAsync(Func<Task> call, CancellationToken ct)
    {
        try
        {
            await call().ConfigureAwait(false);
            Record(null, ct);
        }
        catch (Exception ex)
        {
            Record(ex, ct);
            throw;
        }
    }

    private void Record(Exception? error, CancellationToken ct)
    {
        if (OutcomeOf(error, ct.IsCancellationRequested) is { } outcome)
        {
            metrics.ProviderRequest(provider, partition, outcome);
        }
    }

    /// <summary>Meters the session calls that reach the provider. <see cref="RewindAsync"/> and
    /// <see cref="Serialize"/> are bookkeeping on the session's own state and pass through uncounted.</summary>
    private sealed class MeteredSession(IUploadSession inner, MeteredAdapter owner) : IUploadSession
    {
        public long BytesAccepted => inner.BytesAccepted;

        public int NextPartNumber => inner.NextPartNumber;

        public bool SupportsUnorderedParts => inner.SupportsUnorderedParts;

        public Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct) =>
            owner.MeterAsync(() => inner.WritePartAsync(partNumber, content, length, ct), ct);

        public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct) =>
            inner.RewindAsync(bytesAccepted, nextPartNumber, ct);

        public string Serialize() => inner.Serialize();

        public Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct) =>
            owner.MeterAsync(() => inner.CompleteAsync(options, ct), ct);

        public Task AbortAsync(CancellationToken ct) => owner.MeterAsync(() => inner.AbortAsync(ct), ct);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}

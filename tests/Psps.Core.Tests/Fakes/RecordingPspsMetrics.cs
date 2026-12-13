using System.Collections.Concurrent;
using Psps.Core.Abstractions;

namespace Psps.Core.Tests.Fakes;

/// <summary>An <see cref="IPspsMetrics"/> that keeps what it was told, so a test can assert on the exact
/// label values and byte counts Core reports (DS §13) without a metrics library.</summary>
public sealed class RecordingPspsMetrics : IPspsMetrics
{
    private readonly ConcurrentDictionary<(string Direction, string Partition), long> _bytes = new();
    private readonly ConcurrentQueue<(string Provider, string Partition, string Outcome)> _requests = new();

    public IReadOnlyCollection<(string Provider, string Partition, string Outcome)> ProviderRequests => [.. _requests];

    public void TransferBytes(string direction, string partition, long bytes) =>
        _bytes.AddOrUpdate((direction, partition), bytes, (_, total) => total + bytes);

    public void ProviderRequest(string provider, string partition, string outcome) =>
        _requests.Enqueue((provider, partition, outcome));

    public long Bytes(string direction, string partition) =>
        _bytes.TryGetValue((direction, partition), out var total) ? total : 0;

    public int Requests(string partition, string outcome) =>
        _requests.Count(r => r.Partition == partition && r.Outcome == outcome);
}

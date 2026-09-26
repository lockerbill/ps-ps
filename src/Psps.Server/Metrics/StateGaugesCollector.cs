using Psps.Core.Abstractions.Index;
using Psps.Core.Services;
using Psps.Server.Api.Rest;

namespace Psps.Server.Metrics;

/// <summary>Sets the four DS §13 gauges — <c>psps_partition_free_bytes</c>, <c>psps_jobs</c>,
/// <c>psps_upload_sessions_active</c>, <c>psps_part_buffer_bytes</c> — from the index, on scrape. Nothing on
/// the request path pays for them: they are read when <c>GET /metrics</c> asks, with one query each
/// (partitions, a jobs <c>GROUP BY</c>, a sessions count, the buffered-bytes sum) plus the part buffer's
/// in-memory in-flight counter.
///
/// <para>A refresh is good for <see cref="CacheFor"/>: a scrape inside that window serves the gauges as the
/// last refresh left them, so a scraper polling every second costs the index one round of queries per five
/// seconds. Concurrent scrapes share one refresh. A refresh that fails is logged and the previous values are
/// served — the request counters in the same scrape are still worth having.</para>
///
/// <para>Label sets that disappear are removed rather than left at their last value: a partition that was
/// removed, or whose capacity became unknown, has no free-bytes series; a (kind, status) pair with no jobs
/// left reads 0.</para></summary>
public sealed class StateGaugesCollector(
    IServiceScopeFactory scopes,
    PartBufferService partBuffer,
    PrometheusPspsMetrics metrics,
    ILogger<StateGaugesCollector> log,
    TimeProvider? time = null)
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(5);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HashSet<string> _partitions = new(StringComparer.Ordinal);
    private readonly HashSet<(string Kind, string Status)> _jobs = [];
    private DateTimeOffset? _refreshedAt;

    public async Task RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            if (_refreshedAt is { } last && now - last < CacheFor)
            {
                return;
            }

            try
            {
                await CollectAsync(now, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Could not refresh the metrics gauges; serving the previous values");
            }

            // Stamped after a failure too: a broken index is not retried by every scrape in a tight loop.
            _refreshedAt = now;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CollectAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;

        var partitions = await services.GetRequiredService<IPartitionRepository>().GetAllAsync(ct).ConfigureAwait(false);
        var jobs = await services.GetRequiredService<IJobRepository>().CountByKindAndStatusAsync(ct).ConfigureAwait(false);
        var uploads = services.GetRequiredService<IUploadRepository>();
        var sessions = await uploads.CountActiveAsync(now, ct).ConfigureAwait(false);
        var buffered = await uploads.SumBufferedBytesAsync(ct).ConfigureAwait(false);

        SetPartitionFreeBytes(partitions);
        SetJobs(jobs);
        metrics.UploadSessionsActive.Set(sessions);
        metrics.PartBufferBytes.Set(buffered + partBuffer.InflightBytes);
    }

    private void SetPartitionFreeBytes(IReadOnlyList<Core.Domain.Partition> partitions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var partition in partitions)
        {
            if (StatusEndpoints.FreeBytes(partition) is { } free)
            {
                metrics.PartitionFreeBytes.WithLabels(partition.Name).Set(free);
                seen.Add(partition.Name);
            }
        }

        foreach (var gone in _partitions.Where(name => !seen.Contains(name)))
        {
            metrics.PartitionFreeBytes.RemoveLabelled(gone);
        }

        _partitions.Clear();
        _partitions.UnionWith(seen);
    }

    private void SetJobs(IReadOnlyList<JobCount> counts)
    {
        var seen = new HashSet<(string Kind, string Status)>();
        foreach (var count in counts)
        {
            metrics.Jobs.WithLabels(count.Kind, count.Status).Set(count.Count);
            seen.Add((count.Kind, count.Status));
        }

        foreach (var (kind, status) in _jobs.Where(pair => !seen.Contains(pair)))
        {
            metrics.Jobs.WithLabels(kind, status).Set(0);
            seen.Add((kind, status));
        }

        _jobs.UnionWith(seen);
    }
}

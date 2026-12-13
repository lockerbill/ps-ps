using System.Globalization;
using Prometheus;
using Psps.Core.Abstractions;

namespace Psps.Server.Metrics;

/// <summary>The seven DS §13 metric families, over prometheus-net, in a <see cref="CollectorRegistry"/> this
/// instance owns rather than prometheus-net's process-wide default one. The server registers one of these
/// per host, so what one host counts is never in another host's scrape — a process that builds several
/// hosts (<c>Psps.Server.Tests</c>) would otherwise have every host's counters in every scrape, and a
/// family registered twice with different labels would throw. The custom registry also carries none of
/// prometheus-net's default process/.NET metrics: <c>/metrics</c> exposes exactly the DS §13 set.
///
/// <para>Counters are fed per event — <see cref="IPspsMetrics"/> from Core, <see cref="RecordRequest"/> from
/// <see cref="RequestMetricsMiddleware"/>. Gauges are set on scrape by <see cref="StateGaugesCollector"/>.
/// No label value is ever a user path, an object key, a token or a query string: <c>api</c>, <c>route</c>
/// and <c>status</c> come from the endpoint's route template or S3 operation name, and <c>partition</c>,
/// <c>provider</c>, <c>kind</c> are operator-chosen names from bounded sets.</para></summary>
public sealed class PrometheusPspsMetrics : IPspsMetrics
{
    /// <summary>What <c>GET /metrics</c> answers with: the Prometheus text exposition format, version 0.0.4.</summary>
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    // Where `partition` sits in each counter's label names (the constructor below).
    private const int TransferPartitionLabel = 1;
    private const int ProviderPartitionLabel = 1;

    private readonly Counter _requests;
    private readonly Counter _transferBytes;
    private readonly Counter _providerRequests;

    public PrometheusPspsMetrics()
    {
        var factory = Prometheus.Metrics.WithCustomRegistry(Registry);

        _requests = factory.CreateCounter(
            "psps_requests_total",
            "HTTP requests answered, by API surface (rest, s3, share, none), route template or S3 operation, and status code.",
            ["api", "route", "status"]);
        _transferBytes = factory.CreateCounter(
            "psps_transfer_bytes_total",
            "Client bytes accepted into (in) or served out of (out) a partition.",
            ["direction", "partition"]);
        _providerRequests = factory.CreateCounter(
            "psps_provider_requests_total",
            "Storage adapter calls, by provider kind, partition name and outcome (ok, error, throttled, unavailable).",
            ["provider", "partition", "outcome"]);

        PartitionFreeBytes = factory.CreateGauge(
            "psps_partition_free_bytes",
            "Bytes a partition can still take: capacity minus used, reserved and headroom, as GET /v1/status reports it. Absent while the capacity is unknown.",
            ["partition"]);
        Jobs = factory.CreateGauge(
            "psps_jobs",
            "Jobs in the index, by kind and status.",
            ["kind", "status"]);
        UploadSessionsActive = factory.CreateGauge(
            "psps_upload_sessions_active",
            "Resumable and multipart upload sessions that have not expired.");
        PartBufferBytes = factory.CreateGauge(
            "psps_part_buffer_bytes",
            "Bytes held in the out-of-order part buffer: parts persisted as buffered plus parts being written to it.");
    }

    public CollectorRegistry Registry { get; } = Prometheus.Metrics.NewCustomRegistry();

    public Gauge PartitionFreeBytes { get; }

    public Gauge Jobs { get; }

    public Gauge UploadSessionsActive { get; }

    public Gauge PartBufferBytes { get; }

    public void TransferBytes(string direction, string partition, long bytes)
    {
        if (bytes > 0)
        {
            _transferBytes.WithLabels(direction, partition).Inc(bytes);
        }
    }

    public void ProviderRequest(string provider, string partition, string outcome) =>
        _providerRequests.WithLabels(provider, partition, outcome).Inc();

    public void RecordRequest(string api, string route, int status) =>
        _requests.WithLabels(api, route, status.ToString(CultureInfo.InvariantCulture)).Inc();

    /// <summary>Removes every <c>psps_transfer_bytes_total</c> and <c>psps_provider_requests_total</c> series
    /// whose <c>partition</c> label is not one of <paramref name="partitionNames"/>: a partition that was
    /// removed or renamed (ADR-0033). <see cref="StateGaugesCollector"/> calls it on each gauge refresh with
    /// the index's current names. A call still in flight under an old name can re-create its series; the
    /// next refresh removes it again.</summary>
    public void RemovePartitionSeriesExcept(IReadOnlySet<string> partitionNames)
    {
        ArgumentNullException.ThrowIfNull(partitionNames);

        RemoveStale(_transferBytes, TransferPartitionLabel, partitionNames);
        RemoveStale(_providerRequests, ProviderPartitionLabel, partitionNames);
    }

    private static void RemoveStale(Counter counter, int partitionLabel, IReadOnlySet<string> partitionNames)
    {
        // Materialised first: label sets are removed while the list of them is being walked.
        foreach (var labels in counter.GetAllLabelValues().ToList())
        {
            if (!partitionNames.Contains(labels[partitionLabel]))
            {
                counter.RemoveLabelled(labels);
            }
        }
    }
}

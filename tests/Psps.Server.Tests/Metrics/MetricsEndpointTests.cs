using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Server.Api.Json;
using Psps.Server.Metrics;
using Psps.Server.Tests.S3;
using Psps.Server.Tests.Support;
using StorageUnavailableException = Psps.Core.Abstractions.Storage.StorageUnavailableException;

namespace Psps.Server.Tests.Metrics;

/// <summary><c>GET /metrics</c> (DS §13, FS §13, M11.6): the Prometheus text exposition of the seven DS §13
/// families, behind an <c>ro</c> key by default (ADR-0028). One Kestrel factory for the class — the S3 SDK
/// needs a real socket — so counters are shared between the facts here and every fact asserts on a DELTA
/// between two scrapes. The gauge cache runs on a <see cref="FakeClock"/> the test advances, so a scrape that
/// has to see fresh gauges can, and the cache itself is observable.</summary>
public sealed class MetricsEndpointTests : IAsyncLifetime
{
    private const string P1 = "p1";
    private const string Faulty = "metrics-faulty";
    private const string Bucket = "metrics-objects";
    private const int PartSize = 1024;

    private readonly FakeClock _clock = new();
    private readonly TestJobHandler _jobs = new(TestJobHandler.TestKind);

    private PspsFactory _factory = null!;
    private string _roKey = "";

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Faulty);
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.UseKestrel = true;
            o.CreateDefaultPartition = false;
            o.RegisterFaultyLocalFs = true;
            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture);
            o.ConfigureServices = services =>
            {
                // The fake clock reaches the gauge cache and nothing else: the rest of the server keeps real
                // time, so nothing that waits on a timer can hang on a clock the test never advances.
                services.AddSingleton(sp => new StateGaugesCollector(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<PartBufferService>(),
                    sp.GetRequiredService<PrometheusPspsMetrics>(),
                    sp.GetRequiredService<ILogger<StateGaugesCollector>>(),
                    _clock));
                services.AddSingleton<IJobHandler>(_jobs);
            };
        });

        // Capacities are config only (nothing is written near them), and well above the default 512 MiB
        // headroom. P1 is the larger, so an upload that names no partition lands there.
        await _factory.AddLocalFsPartitionAsync(P1, capacityBytes: 4L * 1024 * 1024 * 1024);
        await _factory.AddPartitionAsync(Faulty, "localfs-faulty", capacityBytes: 2L * 1024 * 1024 * 1024);
        _roKey = await _factory.CreateKeyAsync(ApiScope.Ro);
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Faulty);
        await _factory.DisposeAsync();
    }

    // ---------------------------------------------------------------- the endpoint

    [Fact]
    public async Task Without_a_key_metrics_answers_401()
    {
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await Envelope.ReadAsync(response, TestContext.Current.CancellationToken)).Code.Should().Be("Unauthorized");
    }

    [Fact]
    public async Task With_an_ro_key_metrics_answers_the_0_0_4_text_format_with_all_seven_families()
    {
        using var client = _factory.CreateClient(_roKey);

        using var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/plain");
        response.Content.Headers.ContentType.Parameters
            .Should().Contain(p => p.Name == "version" && p.Value == "0.0.4");

        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        foreach (var (name, type) in MetricsScrape.Families)
        {
            body.Should().Contain($"# TYPE {name} {type}", "every DS §13 family is exposed");
        }
    }

    /// <summary><c>metrics</c> is a reserved volume name (ADR-0010), and <c>GET /metrics</c> being a REST route
    /// now does not make <c>PUT /metrics</c> anything but an S3 <c>CreateBucket</c> for a name the rules
    /// refuse.</summary>
    [Fact]
    public async Task Metrics_is_still_not_a_bucket()
    {
        using var s3 = await S3ClientAsync();

        var error = await Assert.ThrowsAsync<AmazonS3Exception>(
            () => s3.PutBucketAsync("metrics", TestContext.Current.CancellationToken));

        error.ErrorCode.Should().Be("InvalidBucketName");
    }

    // ---------------------------------------------------------------- counters

    [Fact]
    public async Task A_rest_upload_and_download_count_their_bytes_in_and_out_of_the_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var payload = TestData.RandomBytes(1000, seed: 601);
        var before = await ScrapeAsync(ct);

        using (var put = await admin.PutContentAsync("/metrics-rest/a.bin", payload, r => r.Headers.Add("X-Psps-Partition", P1), ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await admin.GetBytesAsync("/metrics-rest/a.bin", ct)).Should().Equal(payload);

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", P1), 1000, ct);
        after.Delta(before, MetricsScrape.Transfer("in", P1)).Should().Be(1000);
        after.Delta(before, MetricsScrape.Requests("rest", "/v1/files/content", 200)).Should().Be(1);
        after.Delta(before, MetricsScrape.Requests("rest", "/v1/files/content", 201)).Should().Be(1);
    }

    [Fact]
    public async Task A_range_download_counts_only_the_bytes_it_served()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (await admin.PutContentAsync("/metrics-rest/range.bin", TestData.RandomBytes(1000, seed: 602), r => r.Headers.Add("X-Psps-Partition", P1), ct))
        {
        }

        var before = await ScrapeAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, HttpExtensions.ContentUri("/metrics-rest/range.bin"));
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 109);
        using (var response = await admin.SendAsync(request, ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
            (await response.Content.ReadAsByteArrayAsync(ct)).Should().HaveCount(10);
        }

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", P1), 10, ct);
        after.Delta(before, MetricsScrape.Requests("rest", "/v1/files/content", 206)).Should().Be(1);
    }

    /// <summary>A download that dies partway counts what was actually written, not what was promised: the
    /// provider stream here ends after 10 of 1000 bytes, the server aborts the connection, and 10 is the
    /// number.</summary>
    [Fact]
    public async Task An_aborted_download_counts_what_was_written()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (var put = await admin.PutContentAsync("/metrics-rest/cut.bin", TestData.RandomBytes(1000, seed: 603), r => r.Headers.Add("X-Psps-Partition", Faulty), ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        var before = await ScrapeAsync(ct);
        FaultyAdapterControl.For(Faulty).TruncateReadsAt = 10;
        try
        {
            var act = async () =>
            {
                using var response = await admin.GetAsync(HttpExtensions.ContentUri("/metrics-rest/cut.bin"), ct);
                await response.Content.ReadAsByteArrayAsync(ct);
            };

            await act.Should().ThrowAsync<Exception>("the server aborts a body it cannot finish");
        }
        finally
        {
            FaultyAdapterControl.For(Faulty).TruncateReadsAt = null;
        }

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", Faulty), 10, ct);
        after.Delta(before, MetricsScrape.Transfer("out", Faulty)).Should().Be(10);
    }

    [Fact]
    public async Task An_s3_put_and_get_are_labelled_by_the_operation_name()
    {
        var ct = TestContext.Current.CancellationToken;
        using var s3 = await S3ClientAsync();
        var payload = TestData.RandomBytes(700, seed: 604);
        var before = await ScrapeAsync(ct);

        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "dir/s3.bin", InputStream = new MemoryStream(payload) }, ct);
        using (var get = await s3.GetObjectAsync(Bucket, "dir/s3.bin", ct))
        {
            using var copy = new MemoryStream();
            await get.ResponseStream.CopyToAsync(copy, ct);
            copy.ToArray().Should().Equal(payload);
        }

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", P1), 700, ct);
        after.Delta(before, MetricsScrape.Requests("s3", "PutObject", 200)).Should().Be(1);
        after.Delta(before, MetricsScrape.Requests("s3", "GetObject", 200)).Should().Be(1);
        after.Delta(before, MetricsScrape.Transfer("in", P1)).Should().Be(700);
    }

    [Fact]
    public async Task A_share_download_is_labelled_share_with_the_route_template()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (await admin.PutContentAsync("/metrics-share/shared.bin", TestData.RandomBytes(300, seed: 605), r => r.Headers.Add("X-Psps-Partition", P1), ct))
        {
        }

        var sharePath = await CreateShareAsync(admin, "/metrics-share/shared.bin", ct);
        var before = await ScrapeAsync(ct);

        using var anonymous = _factory.CreateClient("");
        (await anonymous.GetByteArrayAsync(sharePath, ct)).Should().HaveCount(300);

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", P1), 300, ct);
        after.Delta(before, MetricsScrape.Requests("share", "/s/{token}", 200)).Should().Be(1);
    }

    /// <summary>The review-focus fact (M11.6): a label is exported verbatim to whoever can scrape, so no label
    /// may ever carry an object key, a user path, a share token or a query string. The route label is the
    /// endpoint's route TEMPLATE or the S3 operation NAME.</summary>
    [Fact]
    public async Task No_label_carries_a_user_path_or_key()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using var anonymous = _factory.CreateClient("");
        using (await admin.PutContentAsync("/metrics-leak/private-name.jpg", TestData.RandomBytes(50, seed: 606), r => r.Headers.Add("X-Psps-Partition", P1), ct))
        {
        }

        var sharePath = await CreateShareAsync(admin, "/metrics-leak/private-name.jpg", ct);
        var token = sharePath["/s/".Length..];

        // An unsigned S3 GET of a key, a REST download by path in the query, a share download by token, and
        // an S3 GET whose key is only reachable because it is signed.
        using (await anonymous.GetAsync("/metrics-leak/private-name.jpg", ct))
        {
        }

        using (await admin.GetAsync("/v1/files/content?path=%2Fprivate-name.jpg", ct))
        {
        }

        using (await admin.GetAsync(HttpExtensions.ContentUri("/metrics-leak/private-name.jpg"), ct))
        {
        }

        using (await anonymous.GetAsync(sharePath, ct))
        {
        }

        using var s3 = await S3ClientAsync();
        using (await s3.GetObjectAsync("metrics-leak", "private-name.jpg", ct))
        {
        }

        var body = (await ScrapeAsync(ct)).Body;

        body.Should().NotContain("private-name");
        body.Should().NotContain("metrics-leak", "a bucket is a top-level user folder name, not an operator label");
        body.Should().NotContain(token);
        body.Should().NotContain("?");
        body.Should().Contain("route=\"GetObject\"", "the unsigned and the signed S3 GET are both labelled by the operation");
    }

    [Fact]
    public async Task A_provider_failure_is_counted_with_its_outcome_under_the_partition_name_and_kind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using (await admin.PutContentAsync("/metrics-fault/f.bin", TestData.RandomBytes(40, seed: 607), r => r.Headers.Add("X-Psps-Partition", Faulty), ct))
        {
        }

        var series = MetricsScrape.Provider("localfs-faulty", Faulty, "unavailable");
        var before = await ScrapeAsync(ct);
        FaultyAdapterControl.For(Faulty).FaultInjector = (op, _) =>
            op == FaultyAdapter.OpRead ? new StorageUnavailableException("localfs", "injected") : null;
        try
        {
            using var response = await admin.GetAsync(HttpExtensions.ContentUri("/metrics-fault/f.bin"), ct);
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        }
        finally
        {
            FaultyAdapterControl.For(Faulty).FaultInjector = null;
        }

        var after = await WaitForAsync(before, series, 1, ct);
        after.Delta(before, series).Should().Be(1);
        after.Value(MetricsScrape.Provider("localfs-faulty", Faulty, "ok")).Should().BeGreaterThan(0, "the upload before it succeeded");
    }

    /// <summary>A HEAD is answered from the index alone: no body leaves the server, so nothing counts
    /// <c>out</c>. A GET of a known size after the two HEADs is the fence: once its bytes are counted, so is
    /// anything the HEADs could have counted.</summary>
    [Fact]
    public async Task A_HEAD_request_counts_no_out_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        using var s3 = await S3ClientAsync();
        using (await admin.PutContentAsync("/metrics-head/h.bin", TestData.RandomBytes(500, seed: 609), r => r.Headers.Add("X-Psps-Partition", P1), ct))
        {
        }

        await s3.PutObjectAsync(new PutObjectRequest { BucketName = Bucket, Key = "head/h.bin", InputStream = new MemoryStream(TestData.RandomBytes(400, seed: 610)) }, ct);
        var before = await ScrapeAsync(ct);

        using (var head = new HttpRequestMessage(HttpMethod.Head, HttpExtensions.ContentUri("/metrics-head/h.bin")))
        using (var response = await admin.SendAsync(head, ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            response.Content.Headers.ContentLength.Should().Be(500);
        }

        (await s3.GetObjectMetadataAsync(Bucket, "head/h.bin", ct)).ContentLength.Should().Be(400);
        (await admin.GetBytesAsync("/metrics-head/h.bin", ct)).Should().HaveCount(500);

        var after = await WaitForAsync(before, MetricsScrape.Transfer("out", P1), 500, ct);
        after.Delta(before, MetricsScrape.Transfer("out", P1)).Should().Be(500, "only the GET served a body");
        after.Delta(before, MetricsScrape.Requests("rest", "/v1/files/content", 200)).Should().Be(2);
        after.Delta(before, MetricsScrape.Requests("s3", "HeadObject", 200)).Should().Be(1);
    }

    /// <summary>A partition that is removed takes its counter series with it at the next gauge refresh: the
    /// name is operator data (ADR-0028), and a series nothing will ever move again is noise in every scrape
    /// until a restart (ADR-0033).</summary>
    [Fact]
    public async Task A_removed_partition_leaves_no_counter_series()
    {
        const string Gone = "gone-part";
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        await _factory.AddLocalFsPartitionAsync(Gone, capacityBytes: 1024L * 1024 * 1024);
        await TrafficAsync(admin, Gone, "/metrics-removed/g.bin", ct);
        await TrafficAsync(admin, P1, "/metrics-removed/kept.bin", ct);

        var during = await ScrapeAsync(ct);
        during.Body.Should().Contain($"partition=\"{Gone}\"", "the traffic was counted under the partition's name");

        using (var deleted = await admin.DeleteAsync($"/v1/partitions/{Gone}?force=true", ct))
        {
            deleted.IsSuccessStatusCode.Should().BeTrue();
        }

        var after = await ScrapeAsync(ct);
        after.Body.Split('\n').Should().NotContain(line => line.Contains(Gone, StringComparison.Ordinal));
        after.Value(MetricsScrape.Transfer("in", P1)).Should().Be(200, "a partition that still exists keeps its series");
        after.Value(MetricsScrape.Provider("localfs", P1, "ok")).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_renamed_partition_leaves_no_series_under_its_old_name()
    {
        const string Old = "old-name";
        const string New = "fresh-name";
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        await _factory.AddLocalFsPartitionAsync(Old, capacityBytes: 1024L * 1024 * 1024);
        await TrafficAsync(admin, Old, "/metrics-renamed/r.bin", ct);
        (await ScrapeAsync(ct)).Body.Should().Contain($"partition=\"{Old}\"");

        using (var renamed = await admin.PatchAsJsonAsync($"/v1/partitions/{Old}", new { name = New }, PspsJsonOptions.Web, ct))
        {
            renamed.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        var renamedAt = await ScrapeAsync(ct);
        (await admin.GetBytesAsync("/metrics-renamed/r.bin", ct)).Should().HaveCount(200);

        var after = await WaitForAsync(renamedAt, MetricsScrape.Transfer("out", New), 200, ct);
        after.Body.Split('\n').Should().NotContain(line => line.Contains(Old, StringComparison.Ordinal));
        after.Value(MetricsScrape.Transfer("out", New)).Should().Be(200, "traffic after the rename is counted under the new name");
    }

    // ---------------------------------------------------------------- gauges

    [Fact]
    public async Task Free_bytes_per_partition_is_what_the_status_endpoint_reports()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient(_roKey);
        var scrape = await ScrapeAsync(ct);

        using var response = await client.GetAsync("/v1/status", ct);
        var status = await response.JsonAsync(ct);
        foreach (var partition in status.GetProperty("partitions").EnumerateArray())
        {
            var name = partition.GetProperty("name").GetString()!;
            var free = partition.GetProperty("freeBytes").GetInt64();
            scrape.Value($"psps_partition_free_bytes{{partition=\"{name}\"}}").Should().Be(free, "partition {0}", name);
        }
    }

    [Fact]
    public async Task Jobs_are_counted_by_kind_and_status()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _jobs.Body = (_, token) => release.Task.WaitAsync(token);
        var queued = MetricsScrape.Jobs(TestJobHandler.TestKind, JobStatus.Queued);
        var running = MetricsScrape.Jobs(TestJobHandler.TestKind, JobStatus.Running);
        var succeeded = MetricsScrape.Jobs(TestJobHandler.TestKind, JobStatus.Succeeded);
        var before = await ScrapeAsync(ct);

        string jobId;
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var job = await scope.ServiceProvider.GetRequiredService<JobService>().EnqueueAsync(
                new EnqueueJob(TestJobHandler.TestKind, new { }, [], [VirtualPath.Parse("/metrics-jobs")]), ct);
            jobId = job.Id;
        }

        var active = await ScrapeAsync(ct);
        (active.Value(queued) + active.Value(running)).Should().Be(before.Value(queued) + before.Value(running) + 1);

        release.SetResult();
        using var admin = _factory.CreateClient();
        await JobsHttp.WaitForTerminalAsync(admin, jobId, ct);

        var done = await ScrapeAsync(ct);
        done.Delta(before, succeeded).Should().Be(1);
        (done.Value(queued) + done.Value(running)).Should().Be(before.Value(queued) + before.Value(running));
    }

    [Fact]
    public async Task Open_upload_sessions_and_the_part_buffer_are_gauged_and_drop_when_the_upload_completes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var payload = TestData.RandomBytes((2 * PartSize) + 10, seed: 608);
        var before = await ScrapeAsync(ct);

        string uploadId;
        using (var begin = await admin.BeginUploadAsync(new { path = "/metrics-sessions/s.bin", size = payload.Length }, ct))
        {
            begin.StatusCode.Should().Be(HttpStatusCode.Created);
            uploadId = (await begin.JsonAsync(ct)).GetProperty("uploadId").GetString()!;
        }

        var open = await ScrapeAsync(ct);
        open.Delta(before, "psps_upload_sessions_active").Should().Be(1);

        // Part 2 ahead of part 1: it waits in the part buffer.
        using (await admin.PutPartAsync(uploadId, 2, payload[PartSize..(2 * PartSize)], ct))
        {
        }

        var buffered = await ScrapeAsync(ct);
        buffered.Delta(before, "psps_part_buffer_bytes").Should().Be(PartSize);

        using (await admin.PutPartAsync(uploadId, 1, payload[..PartSize], ct))
        {
        }

        using (await admin.PutPartAsync(uploadId, 3, payload[(2 * PartSize)..], ct))
        {
        }

        using (var complete = await admin.CompleteUploadAsync(uploadId, null, ct))
        {
            complete.IsSuccessStatusCode.Should().BeTrue();
        }

        var done = await ScrapeAsync(ct);
        done.Delta(before, "psps_upload_sessions_active").Should().Be(0);
        done.Delta(before, "psps_part_buffer_bytes").Should().Be(0);

        // One series per route, not per session: the upload id is in the path, never in a label.
        done.Delta(before, MetricsScrape.Requests("rest", "/v1/uploads/{id}/parts/{partNumber:int}", 200)).Should().Be(3);
        done.Body.Should().NotContain(uploadId);
    }

    /// <summary>Gauges are computed on scrape, from the index, at most once per 5 s: a scraper polling every
    /// second costs the index one round of queries per five seconds, not five.</summary>
    [Fact]
    public async Task Gauges_are_cached_for_five_seconds()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var first = await ScrapeAsync(ct);

        string uploadId;
        using (var begin = await admin.BeginUploadAsync(new { path = "/metrics-cache/c.bin", size = 10 }, ct))
        {
            uploadId = (await begin.JsonAsync(ct)).GetProperty("uploadId").GetString()!;
        }

        try
        {
            _clock.Advance(TimeSpan.FromSeconds(4));
            var cached = await ScrapeAsync(ct, advance: false);
            cached.Delta(first, "psps_upload_sessions_active").Should().Be(0, "four seconds is inside the cache window");

            _clock.Advance(TimeSpan.FromSeconds(2));
            var fresh = await ScrapeAsync(ct, advance: false);
            fresh.Delta(first, "psps_upload_sessions_active").Should().Be(1);
        }
        finally
        {
            using (await admin.DeleteAsync(UploadsHttp.UploadUri(uploadId), ct))
            {
            }
        }
    }

    // ---------------------------------------------------------------- helpers

    private async Task<MetricsScrape> ScrapeAsync(CancellationToken ct, bool advance = true)
    {
        if (advance)
        {
            _clock.Advance(TimeSpan.FromSeconds(6));
        }

        using var client = _factory.CreateClient(_roKey);
        using var response = await client.GetAsync("/metrics", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return MetricsScrape.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>A response can reach the client a moment before the server finishes the bookkeeping after
    /// it, so a counter is polled up to its expected delta rather than read once.</summary>
    private async Task<MetricsScrape> WaitForAsync(MetricsScrape before, string series, double delta, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            var scrape = await ScrapeAsync(ct);
            if (scrape.Delta(before, series) >= delta || DateTime.UtcNow > deadline)
            {
                return scrape;
            }

            await Task.Delay(25, ct);
        }
    }

    /// <summary>An upload to <paramref name="partition"/> and a download back: transfer bytes both ways and
    /// provider requests, all labelled with the partition's name.</summary>
    private static async Task TrafficAsync(HttpClient admin, string partition, string path, CancellationToken ct)
    {
        using (var put = await admin.PutContentAsync(path, TestData.RandomBytes(200, seed: 611), r => r.Headers.Add("X-Psps-Partition", partition), ct))
        {
            put.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        (await admin.GetBytesAsync(path, ct)).Should().HaveCount(200);
    }

    private async Task<AmazonS3Client> S3ClientAsync()
    {
        var (accessKeyId, secret) = await _factory.CreateS3CredentialAsync(ApiScope.Rw);
        var s3 = S3TestClient.Create(_factory, accessKeyId, secret);
        try
        {
            await s3.PutBucketAsync(Bucket, TestContext.Current.CancellationToken);
        }
        catch (AmazonS3Exception ex) when (ex.ErrorCode is "BucketAlreadyOwnedByYou" or "BucketAlreadyExists")
        {
        }

        return s3;
    }

    /// <summary>The share's path (<c>/s/&lt;token&gt;</c>) — the server builds an absolute URL from the
    /// requesting host when <c>server.publicUrl</c> is unset, and only the path is ours to send.</summary>
    private static async Task<string> CreateShareAsync(HttpClient admin, string path, CancellationToken ct)
    {
        using var response = await admin.PostAsJsonAsync("/v1/shares", new { path, expiresIn = "P7D" }, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var url = (await response.JsonAsync(ct)).GetProperty("url").GetString()!;
        return new Uri(url).AbsolutePath;
    }
}

/// <summary><c>metrics.allowAnonymous=true</c> (FS §18): the endpoint answers without a key. A fresh server
/// of its own, which also makes it the place to see every family present before any traffic.</summary>
public sealed class MetricsAnonymousTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Metrics:AllowAnonymous"] = "true");

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task With_allowAnonymous_metrics_answers_without_a_key_and_every_family_is_there_at_zero()
    {
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        foreach (var (name, type) in MetricsScrape.Families)
        {
            body.Should().Contain($"# TYPE {name} {type}");
        }

        var scrape = MetricsScrape.Parse(body);
        scrape.Series.Should().ContainKey("psps_upload_sessions_active").WhoseValue.Should().Be(0);
        scrape.Series.Should().ContainKey("psps_part_buffer_bytes").WhoseValue.Should().Be(0);
        scrape.Series.Should().ContainKey("psps_partition_free_bytes{partition=\"local-1\"}");
    }

    [Fact]
    public async Task An_api_key_is_still_accepted_when_anonymous_access_is_allowed()
    {
        using var client = _factory.CreateClient();

        using var response = await client.GetAsync("/metrics", TestContext.Current.CancellationToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }
}

/// <summary>A parsed Prometheus text exposition: every sample line as <c>name{labels}</c> → value, keyed
/// exactly as the exporter wrote it.</summary>
internal sealed class MetricsScrape
{
    public static readonly (string Name, string Type)[] Families =
    [
        ("psps_requests_total", "counter"),
        ("psps_transfer_bytes_total", "counter"),
        ("psps_provider_requests_total", "counter"),
        ("psps_partition_free_bytes", "gauge"),
        ("psps_jobs", "gauge"),
        ("psps_upload_sessions_active", "gauge"),
        ("psps_part_buffer_bytes", "gauge"),
    ];

    private MetricsScrape(string body, Dictionary<string, double> series)
    {
        Body = body;
        Series = series;
    }

    public string Body { get; }

    public IReadOnlyDictionary<string, double> Series { get; }

    public static string Requests(string api, string route, int status) =>
        $"psps_requests_total{{api=\"{api}\",route=\"{route}\",status=\"{status.ToString(CultureInfo.InvariantCulture)}\"}}";

    public static string Transfer(string direction, string partition) =>
        $"psps_transfer_bytes_total{{direction=\"{direction}\",partition=\"{partition}\"}}";

    public static string Provider(string provider, string partition, string outcome) =>
        $"psps_provider_requests_total{{provider=\"{provider}\",partition=\"{partition}\",outcome=\"{outcome}\"}}";

    public static string Jobs(string kind, string status) => $"psps_jobs{{kind=\"{kind}\",status=\"{status}\"}}";

    public static MetricsScrape Parse(string body)
    {
        var series = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var space = line.LastIndexOf(' ');
            series[line[..space]] = double.Parse(line[(space + 1)..], CultureInfo.InvariantCulture);
        }

        return new MetricsScrape(body, series);
    }

    public double Value(string key) => Series.TryGetValue(key, out var value) ? value : 0;

    public double Delta(MetricsScrape before, string key) => Value(key) - before.Value(key);
}

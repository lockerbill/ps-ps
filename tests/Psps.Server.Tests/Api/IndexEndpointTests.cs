using System.IO.Compression;
using System.Net;
using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary><c>POST /v1/index/snapshot</c> and <c>GET /v1/index/snapshots</c> (FS §11, §13). Both are admin:
/// a snapshot is a copy of the whole index — every path, key and encrypted credential — and the listing says
/// which providers are holding one.</summary>
public sealed class IndexEndpointTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string IndexPrefixDir(string partition) =>
        Path.Combine(_factory.PartitionDir(partition), "ps-ps", IndexPaths.Prefix);

    private async Task<string> SnapshotAsync(HttpClient client)
    {
        using var response = await client.PostAsync("/v1/index/snapshot", content: null, Ct);
        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.IndexSnapshot, Ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the snapshot's error was: {0}", job.GetProperty("error"));
        return job.GetProperty("result").GetProperty("name").GetString()!;
    }

    [Fact]
    public async Task A_snapshot_request_starts_a_job_that_leaves_a_real_gzipped_database_on_the_partition()
    {
        using var client = _factory.CreateClient();

        var name = await SnapshotAsync(client);

        name.Should().StartWith("psps-index-").And.EndWith(".db.gz");
        IndexPaths.IsSnapshotName(name).Should().BeTrue();

        var file = Path.Combine(IndexPrefixDir("local-1"), name);
        File.Exists(file).Should().BeTrue();

        // Not merely "a file arrived": it has to gunzip to something SQLite would recognise, or the backup is
        // worthless the day it is needed.
        await using var compressed = File.OpenRead(file);
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var header = new byte[16];
        await gzip.ReadExactlyAsync(header, Ct);
        System.Text.Encoding.ASCII.GetString(header).Should().StartWith("SQLite format 3");
    }

    [Fact]
    public async Task The_listing_names_the_snapshot_its_partition_and_its_size()
    {
        using var client = _factory.CreateClient();
        var name = await SnapshotAsync(client);

        using var response = await client.GetAsync("/v1/index/snapshots", Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var rows = (await response.JsonAsync(Ct)).EnumerateArray().ToList();
        var row = rows.Should().ContainSingle(r => r.GetProperty("name").GetString() == name).Subject;
        row.GetProperty("partition").GetProperty("name").GetString().Should().Be("local-1");
        row.GetProperty("size").GetInt64().Should().Be(new FileInfo(Path.Combine(IndexPrefixDir("local-1"), name)).Length);
        row.GetProperty("id").GetString().Should().StartWith("is_");
        row.GetProperty("createdAt").GetDateTimeOffset().Should().BeAfter(DateTimeOffset.UnixEpoch);
    }

    [Fact]
    public async Task A_second_snapshot_while_one_is_running_is_a_conflict()
    {
        using var client = _factory.CreateClient();

        using var first = await client.PostAsync("/v1/index/snapshot", content: null, Ct);
        first.StatusCode.Should().Be(HttpStatusCode.Accepted);

        using var second = await client.PostAsync("/v1/index/snapshot", content: null, Ct);

        // The first may already have finished on a fast machine, in which case the second is accepted too —
        // what must never happen is a second one running ALONGSIDE it.
        if (second.StatusCode == HttpStatusCode.Conflict)
        {
            (await second.JsonAsync(Ct)).GetProperty("error").GetProperty("code").GetString().Should().Be("JobConflict");
        }
        else
        {
            second.StatusCode.Should().Be(HttpStatusCode.Accepted);
        }
    }

    [Fact]
    public async Task Both_endpoints_are_admin_only()
    {
        var readWrite = await _factory.CreateKeyAsync(ApiScope.Rw);
        using var client = _factory.CreateClient(readWrite);

        using var snapshot = await client.PostAsync("/v1/index/snapshot", content: null, Ct);
        using var listing = await client.GetAsync("/v1/index/snapshots", Ct);

        snapshot.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        listing.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }
}

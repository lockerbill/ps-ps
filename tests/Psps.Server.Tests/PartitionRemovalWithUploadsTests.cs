using System.Globalization;
using System.Net;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Psps.Index;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>Removing a partition that still has an in-flight resumable upload session (FS §4.2, DS §3.2).
/// <c>uploads.partition_id</c> and the session's <c>upload</c> reservation are non-deferrable RESTRICT FKs, so
/// the removal has to notice the session: without <c>force</c> it is a 409 like any other "still in use"
/// refusal, and with <c>force</c> every session is aborted properly first — provider session, temp object,
/// buffer files, reservation and row.</summary>
public sealed class PartitionRemovalWithUploadsTests : IAsyncLifetime
{
    private const int PartSize = 1024 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o =>
            o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture));

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Removing_a_partition_with_a_live_upload_session_is_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        // No blobs on the partition at all — the only reason to refuse is the session.
        await UploadsApiTests.BeginAsync(client, "/vol/in-flight.bin", PartSize, ct);
        var id = await PartitionIdAsync(client, ct);

        using var response = await client.DeleteAsync($"/v1/partitions/{id}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("Conflict");
        envelope.Message.Should().Contain("upload session");

        using var stillThere = await client.GetAsync("/v1/partitions/local-1", ct);
        stillThere.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Force_removing_a_partition_aborts_its_upload_sessions_first()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes((2 * PartSize) + 64, seed: 31);
        var parts = UploadsApiTests.Split(payload);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/forced.bin", payload.Length, ct);

        // Part 2 arrives before part 1, so the session owns a buffer file as well as a reservation and a
        // temp object on the provider.
        using (var buffered = await client.PutPartAsync(session.UploadId, 2, parts[1].Bytes, ct))
        {
            buffered.StatusCode.Should().Be(HttpStatusCode.OK);
            (await buffered.JsonAsync(ct)).GetProperty("buffered").GetBoolean().Should().BeTrue();
        }

        var bufferDirectory = Path.Combine(_factory.DataDir, "partbuf", session.UploadId);
        Directory.EnumerateFiles(bufferDirectory).Should().NotBeEmpty();
        (await ReservationCountAsync()).Should().Be(1);

        var id = await PartitionIdAsync(client, ct);
        using var response = await client.DeleteAsync($"/v1/partitions/{id}?force=true", ct);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var partitionGone = await client.GetAsync($"/v1/partitions/{id}", ct);
        partitionGone.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var sessionGone = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct);
        sessionGone.StatusCode.Should().Be(HttpStatusCode.NotFound);

        (await ReservationCountAsync()).Should().Be(0);
        Directory.Exists(bufferDirectory).Should().BeFalse();
    }

    private static async Task<string> PartitionIdAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/partitions/local-1", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.JsonAsync(ct)).GetProperty("id").GetString()!;
    }

    /// <summary>Reads <c>reservations</c> straight out of the index: the row belongs to a partition that is
    /// about to be deleted, so it cannot be observed through the partition's own <c>reservedBytes</c>
    /// afterwards. WAL mode (see <c>SqlitePragmaInterceptor</c>) makes a second reader safe.</summary>
    private async Task<long> ReservationCountAsync()
    {
        var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(_factory.DataDir));
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken).ConfigureAwait(false);
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT COUNT(*) FROM reservations";
                return (long)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken).ConfigureAwait(false))!;
            }
        }
    }
}

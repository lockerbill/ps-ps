using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>The resumable-upload REST surface (FS §6.2, §13; task-6-brief.md). The part size is pinned to
/// 1 MiB so a multi-part upload is a few kilobytes of test data rather than the 32 MiB default. Expiry and the
/// full-part-buffer case need their own server configuration and live in
/// <see cref="UploadsExpiryTests"/> / <see cref="UploadsPartBufferTests"/>.</summary>
public sealed class UploadsApiTests : IAsyncLifetime
{
    internal const int PartSize = 1024 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Upload:PartSize"] = PartSize.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Three_part_upload_round_trips_with_a_composite_etag()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes((2 * PartSize) + 512);
        var sha = Sha256(payload);
        var session = await BeginAsync(client, "/vol/three-parts.bin", payload.Length, ct);

        session.PartSize.Should().Be(PartSize);
        session.NextPart.Should().Be(1);

        foreach (var (part, bytes) in Split(payload))
        {
            using var partResponse = await client.PutPartAsync(session.UploadId, part, bytes, ct);
            partResponse.StatusCode.Should().Be(HttpStatusCode.OK);

            var json = await partResponse.JsonAsync(ct);
            json.GetProperty("partNumber").GetInt32().Should().Be(part);
            json.GetProperty("nextPart").GetInt32().Should().Be(part + 1);
            json.GetProperty("buffered").GetBoolean().Should().BeFalse();
        }

        using var complete = await client.CompleteUploadAsync(session.UploadId, sha, ct);
        complete.StatusCode.Should().Be(HttpStatusCode.Created);
        complete.Headers.GetValues("X-Psps-Sha256").Should().ContainSingle().Which.Should().Be(sha);
        complete.Headers.GetValues("X-Psps-Partition").Should().ContainSingle().Which.Should().Be("local-1");
        complete.Headers.ETag!.Tag.Should().EndWith("-3\"");

        var node = await complete.JsonAsync(ct);
        node.GetProperty("path").GetString().Should().Be("/vol/three-parts.bin");
        node.GetProperty("size").GetInt64().Should().Be(payload.Length);

        (await client.GetBytesAsync("/vol/three-parts.bin", ct)).Should().Equal(payload);

        // The session is gone once it is committed.
        using var gone = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct);
        gone.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Single_part_upload_gets_a_quoted_md5_etag()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(4096, seed: 11);
        var session = await BeginAsync(client, "/vol/one-part.bin", payload.Length, ct);

        using (var part = await client.PutPartAsync(session.UploadId, 1, payload, ct))
        {
            part.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var complete = await client.CompleteUploadAsync(session.UploadId, null, ct);
        complete.StatusCode.Should().Be(HttpStatusCode.Created);
        complete.Headers.ETag!.Tag.Should().Be($"\"{Convert.ToHexStringLower(MD5.HashData(payload))}\"");
    }

    [Fact]
    public async Task Get_and_list_report_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(PartSize + 32, seed: 12);
        var session = await BeginAsync(client, "/vol/listed.bin", payload.Length, ct);
        using (await client.PutPartAsync(session.UploadId, 1, payload[..PartSize], ct)) { }

        using var status = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct);
        status.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await status.JsonAsync(ct);
        json.GetProperty("uploadId").GetString().Should().Be(session.UploadId);
        json.GetProperty("path").GetString().Should().Be("/vol/listed.bin");
        json.GetProperty("nextPart").GetInt32().Should().Be(2);
        json.GetProperty("bytesReceived").GetInt64().Should().Be(PartSize);
        json.GetProperty("partSize").GetInt64().Should().Be(PartSize);
        json.GetProperty("declaredSize").GetInt64().Should().Be(payload.Length);

        using var list = await client.GetAsync("/v1/uploads", ct);
        list.StatusCode.Should().Be(HttpStatusCode.OK);
        var items = (await list.JsonAsync(ct)).GetProperty("items").EnumerateArray().ToList();
        items.Should().Contain(i => i.GetProperty("uploadId").GetString() == session.UploadId);
    }

    [Fact]
    public async Task Abort_removes_the_session()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await BeginAsync(client, "/vol/aborted.bin", PartSize + 16, ct);
        using (await client.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(PartSize, seed: 13), ct)) { }

        using (var abort = await client.DeleteAsync(UploadsHttp.UploadUri(session.UploadId), ct))
        {
            abort.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        using var after = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct);
        after.StatusCode.Should().Be(HttpStatusCode.NotFound);

        LeftoverTempFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Part_without_content_length_is_411()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await BeginAsync(client, "/vol/no-length.bin", null, ct);

        using var request = new HttpRequestMessage(HttpMethod.Put, UploadsHttp.PartUri(session.UploadId, 1))
        {
            Content = new NoLengthContent(TestData.RandomBytes(64, seed: 14)),
        };

        using var response = await client.SendAsync(request, ct);
        response.StatusCode.Should().Be((HttpStatusCode)411);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("LengthRequired");
    }

    [Fact]
    public async Task Resending_an_identical_part_is_idempotent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(PartSize + 64, seed: 15);
        var session = await BeginAsync(client, "/vol/resend.bin", payload.Length, ct);
        var first = payload[..PartSize];

        using (await client.PutPartAsync(session.UploadId, 1, first, ct)) { }

        using var again = await client.PutPartAsync(session.UploadId, 1, first, ct);
        again.StatusCode.Should().Be(HttpStatusCode.OK);

        var json = await again.JsonAsync(ct);
        json.GetProperty("nextPart").GetInt32().Should().Be(2);
        json.GetProperty("bytesReceived").GetInt64().Should().Be(PartSize);
    }

    [Fact]
    public async Task Resending_a_part_with_different_content_is_400_InvalidPart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await BeginAsync(client, "/vol/different-resend.bin", PartSize + 64, ct);
        using (await client.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(PartSize, seed: 16), ct)) { }

        using var response = await client.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(PartSize, seed: 17), ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("InvalidPart");
    }

    [Fact]
    public async Task Part_of_the_wrong_size_is_400_Validation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await BeginAsync(client, "/vol/short-part.bin", PartSize + 64, ct);

        using var response = await client.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(1024, seed: 18), ct);
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Complete_with_a_missing_part_is_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await BeginAsync(client, "/vol/incomplete.bin", (2 * PartSize) + 8, ct);
        using (await client.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(PartSize, seed: 19), ct)) { }

        using var response = await client.CompleteUploadAsync(session.UploadId, null, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("PartOutOfOrder");
        envelope.Details!.Value.GetProperty("nextPart").GetInt32().Should().Be(2);
    }

    [Fact]
    public async Task Complete_with_a_wrong_sha_is_422_and_leaves_nothing_behind()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes(2048, seed: 20);
        var session = await BeginAsync(client, "/vol/bad-sha.bin", payload.Length, ct);
        using (await client.PutPartAsync(session.UploadId, 1, payload, ct)) { }

        using var response = await client.CompleteUploadAsync(session.UploadId, new string('0', 64), ct);
        response.StatusCode.Should().Be((HttpStatusCode)422);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("ChecksumMismatch");

        using (var status = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct))
        {
            status.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var stat = await client.GetAsync(HttpExtensions.StatUri("/vol/bad-sha.bin"), ct))
        {
            stat.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        LeftoverTempFiles().Should().BeEmpty();
    }

    [Fact]
    public async Task Begin_with_overwrite_false_on_an_existing_file_is_409()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (await client.PutContentAsync("/vol/taken.bin", TestData.RandomBytes(32, seed: 21), ct: ct)) { }

        using var response = await client.BeginUploadAsync(new { path = "/vol/taken.bin", size = 64, overwrite = false }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("AlreadyExists");
    }

    [Fact]
    public async Task A_session_belongs_to_the_key_that_began_it()
    {
        var ct = TestContext.Current.CancellationToken;

        var ownerToken = await _factory.CreateKeyAsync(ApiScope.Rw, "uploads-owner");
        var otherToken = await _factory.CreateKeyAsync(ApiScope.Rw, "uploads-other");

        using var owner = _factory.CreateClient(ownerToken);
        using var other = _factory.CreateClient(otherToken);
        using var admin = _factory.CreateClient();

        var session = await BeginAsync(owner, "/vol/owned.bin", 1024, ct);

        using (var stranger = await other.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct))
        {
            stranger.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var strangerPart = await other.PutPartAsync(session.UploadId, 1, TestData.RandomBytes(1024, seed: 22), ct))
        {
            strangerPart.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        using (var strangerList = await other.GetAsync("/v1/uploads", ct))
        {
            var items = (await strangerList.JsonAsync(ct)).GetProperty("items").EnumerateArray().ToList();
            items.Should().NotContain(i => i.GetProperty("uploadId").GetString() == session.UploadId);
        }

        using (var forbidden = await other.GetAsync("/v1/uploads?all=true", ct))
        {
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        using var all = await admin.GetAsync("/v1/uploads?all=true", ct);
        all.StatusCode.Should().Be(HttpStatusCode.OK);
        (await all.JsonAsync(ct)).GetProperty("items").EnumerateArray()
            .Should().Contain(i => i.GetProperty("uploadId").GetString() == session.UploadId);
    }

    [Fact]
    public async Task A_session_survives_a_server_restart_between_parts()
    {
        var ct = TestContext.Current.CancellationToken;

        var payload = TestData.RandomBytes((2 * PartSize) + 128, seed: 23);
        var parts = Split(payload);

        string uploadId;
        using (var client = _factory.CreateClient())
        {
            var session = await BeginAsync(client, "/vol/restarted.bin", payload.Length, ct);
            uploadId = session.UploadId;
            using (await client.PutPartAsync(uploadId, 1, parts[0].Bytes, ct)) { }
        }

        await _factory.RestartAsync();

        using (var client = _factory.CreateClient())
        {
            using (var status = await client.GetAsync(UploadsHttp.UploadUri(uploadId), ct))
            {
                (await status.JsonAsync(ct)).GetProperty("nextPart").GetInt32().Should().Be(2);
            }

            using (await client.PutPartAsync(uploadId, 2, parts[1].Bytes, ct)) { }

            await _factory.RestartAsync();
        }

        using (var client = _factory.CreateClient())
        {
            using (await client.PutPartAsync(uploadId, 3, parts[2].Bytes, ct)) { }

            using var complete = await client.CompleteUploadAsync(uploadId, Sha256(payload), ct);
            complete.StatusCode.Should().Be(HttpStatusCode.Created);

            (await client.GetBytesAsync("/vol/restarted.bin", ct)).Should().Equal(payload);
        }
    }

    internal static string Sha256(byte[] payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    /// <summary>Splits a payload into 1-based <see cref="PartSize"/> parts, the last one short.</summary>
    internal static List<(int Number, byte[] Bytes)> Split(byte[] payload)
    {
        var parts = new List<(int, byte[])>();
        for (var offset = 0; offset < payload.Length; offset += PartSize)
        {
            parts.Add((parts.Count + 1, payload[offset..Math.Min(offset + PartSize, payload.Length)]));
        }

        return parts;
    }

    internal static async Task<(string UploadId, long PartSize, int NextPart)> BeginAsync(HttpClient client, string path, long? size, CancellationToken ct)
    {
        using var response = await client.BeginUploadAsync(new { path, size, overwrite = true }, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var json = await response.JsonAsync(ct);
        return (json.GetProperty("uploadId").GetString()!, json.GetProperty("partSize").GetInt64(), json.GetProperty("nextPart").GetInt32());
    }

    private IEnumerable<string> LeftoverTempFiles()
    {
        var providerRoot = Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");
        return Directory.Exists(providerRoot)
            ? Directory.EnumerateFiles(providerRoot, "*", SearchOption.AllDirectories)
                .Where(f => Path.GetFileName(f).StartsWith(".psps-upload-", StringComparison.Ordinal))
            : [];
    }

    private sealed class NoLengthContent(byte[] bytes) : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) =>
            stream.WriteAsync(bytes).AsTask();

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }
}

/// <summary>The out-of-order case with the part buffer disabled (<c>upload.partBufferBytes = 0</c>, DS §6.3):
/// nothing can be held back, so a part that arrives early is refused outright.</summary>
public sealed class UploadsPartBufferTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Upload:PartSize"] = UploadsApiTests.PartSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
            o.ExtraConfig["Upload:PartBufferBytes"] = "0";
        });

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Out_of_order_part_that_cannot_be_buffered_is_409_with_next_part()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var payload = TestData.RandomBytes((2 * UploadsApiTests.PartSize) + 64, seed: 24);
        var parts = UploadsApiTests.Split(payload);
        var session = await UploadsApiTests.BeginAsync(client, "/vol/out-of-order.bin", payload.Length, ct);

        using var response = await client.PutPartAsync(session.UploadId, 2, parts[1].Bytes, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);

        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("PartOutOfOrder");
        envelope.Details!.Value.GetProperty("nextPart").GetInt32().Should().Be(1);
    }
}

/// <summary>Expiry (<c>upload.sessionTtl</c>, DS §6.2): a session whose clock has run out is 410 Gone, not a
/// session that can be pushed along.</summary>
public sealed class UploadsExpiryTests : IAsyncLifetime
{
    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() =>
        _factory = await PspsFactory.CreateAsync(o => o.ExtraConfig["Upload:SessionTtl"] = "00:00:02");

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task An_expired_session_is_410()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        var session = await UploadsApiTests.BeginAsync(client, "/vol/expired.bin", 1024, ct);
        await Task.Delay(TimeSpan.FromSeconds(3), ct);

        using var status = await client.GetAsync(UploadsHttp.UploadUri(session.UploadId), ct);
        status.StatusCode.Should().Be(HttpStatusCode.Gone);
        (await Envelope.ReadAsync(status, ct)).Code.Should().Be("UploadExpired");
    }
}

/// <summary>DS §7.5 / M10.3's case-insensitive sibling guard, over HTTP. Whether the real LocalFs partition on
/// this machine happens to be case-insensitive depends on the host filesystem (ext4 on the repo's ubuntu CI is
/// NOT), so this does not lean on <c>local-1</c> the way the rest of the file does: the partition here is a
/// <c>localfs-faulty</c> one with <see cref="AdapterCapabilities.CaseSensitive"/> explicitly suppressed
/// (<see cref="FaultyAdapterSettings.SuppressedCapabilities"/>), so the guard fires deterministically on every
/// platform CI runs on.</summary>
public sealed class UploadsCaseGuardTests : IAsyncLifetime
{
    private const string Partition = "faulty-case-insensitive";

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        FaultyAdapterControl.For(Partition).SuppressedCapabilities = AdapterCapabilities.CaseSensitive;

        _factory = await PspsFactory.CreateAsync(options =>
        {
            options.RegisterFaultyLocalFs = true;
            options.CreateDefaultPartition = false;
        });

        await _factory.AddPartitionAsync(Partition, "localfs-faulty");
    }

    public async ValueTask DisposeAsync()
    {
        FaultyAdapterControl.Reset(Partition);
        await _factory.DisposeAsync();
    }

    /// <summary>A client error distinct from <c>AlreadyExists</c> (<see cref="UploadsApiTests.Begin_with_overwrite_false_on_an_existing_file_is_409"/>),
    /// because a silent write to whatever candidate placement picked would hide the collision rather than
    /// report it.</summary>
    [Fact]
    public async Task A_name_that_differs_only_by_case_from_an_existing_sibling_is_409_Conflict()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();

        using (await client.PutContentAsync("/vol/report.txt", TestData.RandomBytes(16, seed: 25), ct: ct)) { }

        using var response = await client.PutContentAsync("/vol/Report.txt", TestData.RandomBytes(16, seed: 26), ct: ct);
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("Conflict");

        // The exact original spelling is untouched: the guard rejected before ever touching the provider.
        (await client.GetBytesAsync("/vol/report.txt", ct)).Should().HaveCount(16);
    }
}

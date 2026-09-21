using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;
using static Psps.Adapters.Contract.GoogleDrive.DriveSession;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>A single-request put too large for <c>uploadType=multipart</c> (DS §7.3): above
/// <see cref="GoogleDriveLimits.MultipartMax"/> the adapter drives the resumable protocol itself, with the
/// caller's whole stream as one part.
///
/// <para>Production limits on purpose — 8 MiB chunks on the 256 KiB grid — because the thing worth pinning is
/// that a 20 MiB object goes up as a handful of streamed chunks and nothing is ever held: the alternative
/// this replaced was the adapter refusing the put outright.</para></summary>
public sealed class GoogleDriveLargePutTests
{
    private const int Payload = 20 * 1024 * 1024;

    private const int ChunkSize = 8 * 1024 * 1024;

    private static readonly ProviderPath Path = ProviderPath.Parse("big.bin");

    /// <summary>The 8 MiB-grid chunk PUTs a <see cref="Payload"/>-sized object makes, each answered with the
    /// range Drive would hold after it. The completing PUT is scripted per test.</summary>
    private static ScriptedHandler AcceptDefaultChunks(ScriptedHandler handler)
    {
        for (var sent = 0; sent < Payload; sent += ChunkSize)
        {
            var at = Math.Min(sent + ChunkSize, Payload);
            handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(at));
        }

        return handler;
    }

    [Fact]
    public async Task A_put_above_the_multipart_limit_streams_the_object_as_resumable_chunks()
    {
        var payload = TestBytes(Payload, seed: 41);
        var md5 = Convert.ToHexStringLower(MD5.HashData(payload));

        var handler = AcceptDefaultChunks(Script());
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: Payload, md5: md5)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, limits: GoogleDriveLimits.Default);

        var content = new EofRecordingStream(payload);
        var result = await adapter.PutAsync(Path, content, payload.Length, new PutOptions("text/plain"), Ct);

        content.ReadToEof.Should().BeTrue("Core's hashing stream finalises the blob hash on the zero-length read");

        handler.RequestsMatching(GoogleDriveTestClient.WasResumableInitiate).Should().ContainSingle();
        handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Should().BeEmpty("5 MiB is the multipart ceiling");

        var puts = handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Put, SessionUri));
        puts.Select(put => put.ContentRange).Should().Equal(
            ["bytes 0-8388607/*", "bytes 8388608-16777215/*", "bytes 16777216-20971519/*", $"bytes */{Payload}"],
            "chunks never quote the total; only the completing PUT does");
        puts.SelectMany(put => put.Body).Should().Equal(payload, "the object goes up byte for byte, in order");

        result.Size.Should().Be(Payload);
        result.Md5.Should().Be(md5, "the adapter hashes the bytes as they go past, exactly as the multipart put does");
        result.ProviderHash.Should().Be(md5);
        result.ProviderHashKind.Should().Be("md5");
        GoogleDriveRefs.FromRef(result.Ref).Should().Be("id-big");
    }

    /// <summary>Drive's answer is checked against the hash the adapter took in flight, above the multipart
    /// limit as well as below it: a silently corrupted upload must not be recorded as a good blob.</summary>
    [Fact]
    public async Task A_provider_md5_that_disagrees_with_the_content_is_refused()
    {
        var payload = TestBytes(Payload, seed: 42);

        var handler = AcceptDefaultChunks(Script());
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: Payload, md5: new string('0', 32))));
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, SessionUri), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, limits: GoogleDriveLimits.Default);

        var act = async () => await adapter.PutAsync(Path, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("md5Checksum does not match");
    }

    /// <summary>A 5xx part way through: the chunk carries the caller's forward-only body, so it is never
    /// retried (DS §5.3) even by a pipeline configured to retry. The put fails, no file is created, and the
    /// session this method opened is cancelled rather than left to expire on Drive.</summary>
    [Fact]
    public async Task A_5xx_mid_stream_abandons_the_session_and_creates_nothing()
    {
        var payload = TestBytes(Payload, seed: 43);

        var handler = Script();
        handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(ChunkSize));
        handler.Always(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Error(HttpStatusCode.ServiceUnavailable, "backendError"));
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, SessionUri), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler, Retrying, limits: GoogleDriveLimits.Default);

        var act = async () => await adapter.PutAsync(Path, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();

        handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Put, SessionUri))
            .Should().HaveCount(2, "chunk 1 landed and chunk 2 failed once — a body is never replayed");
        handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Delete, SessionUri)).Should().ContainSingle();
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty("nothing became a file");
    }
}

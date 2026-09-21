using System.Net;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using static Psps.Adapters.Contract.OneDrive.OneDriveSession;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>A single-request put too large for Graph's simple upload (DS §7.4): above
/// <see cref="OneDriveLimits.SimpleMax"/> the adapter drives one upload session itself, with the caller's
/// whole stream as a single part.
///
/// <para>Production limits on purpose — 10 MiB fragments on the 320 KiB grid — because the thing worth
/// pinning is that a 25 MiB object goes up as three streamed fragments and nothing is ever held. 25 MiB is
/// itself a multiple of 320 KiB, so the last fragment carries the object's final byte and Graph answers it
/// with the finished driveItem: the adopted completion is the ordinary path for a round-sized file, not an
/// edge case.</para></summary>
public sealed class OneDriveLargePutTests
{
    private const int Payload = 25 * 1024 * 1024;

    private const int Fragment = 10 * 1024 * 1024;

    /// <summary>The three <c>Content-Range</c> values a <see cref="Payload"/>-sized object produces. Every
    /// one carries the total: Graph requires it on every fragment, which is the whole reason this adapter
    /// sets <see cref="AdapterCapabilities.RequiresUploadLength"/>.</summary>
    private static readonly string[] Ranges =
    [
        $"bytes 0-{Fragment - 1}/{Payload}",
        $"bytes {Fragment}-{(2 * Fragment) - 1}/{Payload}",
        $"bytes {2 * Fragment}-{Payload - 1}/{Payload}",
    ];

    [Fact]
    public async Task A_put_above_the_simple_limit_streams_the_object_as_fragments()
    {
        var payload = TestBytes(Payload, seed: 41);
        var quickXor = QuickXorOf(payload);

        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Fragment, Payload));
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(2 * Fragment, Payload));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01BIG", "big.bin", size: Payload, quickXor: quickXor, eTag: "\"etag-big\""),
                HttpStatusCode.Created));

        await using var adapter = Adapter(handler, limits: OneDriveLimits.Default);

        var content = new EofRecordingStream(payload);
        var result = await adapter.PutAsync(TargetPath, content, payload.Length, new PutOptions("text/plain"), Ct);

        content.ReadToEof.Should().BeTrue("Core's hashing stream finalises the blob hash on the zero-length read");

        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Post, ":/createUploadSession")).Should().ContainSingle();
        handler.RequestsMatching(OneDriveTestClient.WasGraphContaining(HttpMethod.Put, ":/content"))
            .Should().BeEmpty("4 MiB is the simple-upload ceiling");

        var puts = handler.UploadPuts();
        puts.Select(put => put.ContentRange).Should().Equal(Ranges);
        puts.SelectMany(put => put.Body).Should().Equal(payload, "the object goes up byte for byte, in order");
        puts.Should().AllSatisfy(put => put.Header("Authorization").Should().BeNull());

        result.Size.Should().Be(Payload);
        result.ProviderHash.Should().Be(quickXor, "the adapter hashes the bytes as they go past, exactly as the simple put does");
        result.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        result.ETag.Should().Be("\"etag-big\"");
        OneDriveRefs.FromRef(result.Ref).Should().Be("01BIG");
    }

    /// <summary>A personal drive speaks SHA-256 and no QuickXor, so that is the hash taken in flight and
    /// that is the one Graph's answer is checked against (ADR-0016).</summary>
    [Fact]
    public async Task A_put_on_a_personal_drive_checks_the_sha256()
    {
        var payload = TestBytes(Payload, seed: 44);
        var sha = Convert.ToHexString(SHA256.HashData(payload));

        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Fragment, Payload));
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(2 * Fragment, Payload));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01BIG", "big.bin", size: Payload, sha256: sha),
                HttpStatusCode.Created));

        await using var adapter = Adapter(handler, driveType: "personal", limits: OneDriveLimits.Default);

        var result = await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        result.Sha256.Should().Be(sha);
        result.ProviderHash.Should().Be(sha);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.Sha256);
    }

    /// <summary>Graph's answer is checked against the hash the adapter took in flight, above the simple
    /// limit as well as below it: a silently corrupted upload must not be recorded as a good blob.</summary>
    [Fact]
    public async Task A_provider_hash_that_disagrees_with_the_content_is_refused()
    {
        var payload = TestBytes(Payload, seed: 42);

        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Fragment, Payload));
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(2 * Fragment, Payload));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01BIG", "big.bin", size: Payload, quickXor: "AAAAAAAAAAAAAAAAAAAAAAAAAAAA"),
                HttpStatusCode.Created));

        await using var adapter = Adapter(handler, limits: OneDriveLimits.Default);

        var act = async () => await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("does not match");
    }

    /// <summary>A 5xx part way through: the fragment carries the caller's forward-only body, so it is never
    /// retried (DS §5.3) even by a pipeline configured to retry. The put fails, nothing becomes an item, and
    /// the session this method opened is cancelled rather than left to expire on Graph.</summary>
    [Fact]
    public async Task A_5xx_mid_stream_abandons_the_session_and_creates_nothing()
    {
        var payload = TestBytes(Payload, seed: 43);

        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Fragment, Payload));
        handler.Always(
            IsUpload(HttpMethod.Put),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));
        handler.Always(IsUpload(HttpMethod.Delete), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = Adapter(handler, Retrying, limits: OneDriveLimits.Default);

        var act = async () => await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();

        handler.UploadPuts().Should().HaveCount(2, "fragment 1 landed and fragment 2 failed once — a body is never replayed");
        handler.RequestsMatching(WasUpload(HttpMethod.Delete)).Should().ContainSingle("the session is cancelled, not left to expire");
        handler.RequestsMatching(OneDriveTestClient.WasGraphContaining(HttpMethod.Put, ":/content")).Should().BeEmpty();
    }

    private static string QuickXorOf(byte[] payload)
    {
        var hash = new QuickXorHash();
        hash.Append(payload);
        return hash.FinishBase64();
    }
}

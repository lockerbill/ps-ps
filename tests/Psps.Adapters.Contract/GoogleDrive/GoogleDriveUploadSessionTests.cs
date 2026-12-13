using System.Globalization;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.GoogleDrive.DriveSession;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Drive's resumable upload session on the wire (DS §6.2, §7.3): the initiate, the 256 KiB-aligned
/// chunk PUTs and the tail they leave behind, the status probe <see cref="IUploadSession.RewindAsync"/>
/// reconciles ADR-0017's crash window with, and the final PUT that turns the session into a file.
///
/// <para>Drive cannot be reached from the contract suite without a live account, so the
/// <see cref="ScriptedHandler"/> is where the protocol is pinned: every assertion here is about the exact
/// bytes and the exact <c>Content-Range</c> that went out.</para></summary>
public sealed class GoogleDriveUploadSessionTests
{
    private const string RootId = GoogleDriveTestClient.RootFolderId;

    private const int ChunkSize = 4 * 1024 * 1024;

    private static readonly DateTimeOffset Modified = DateTimeOffset.Parse("2026-03-04T05:06:07Z", CultureInfo.InvariantCulture);

    // ---- begin --------------------------------------------------------------

    [Fact]
    public async Task BeginUploadAsync_initiates_a_resumable_session_and_keeps_its_location()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions("text/plain", Modified), Ct);

        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
        session.SupportsUnorderedParts.Should().BeFalse("the running hash of DS §6.2 is only defined in order");

        var initiate = handler.RequestsMatching(GoogleDriveTestClient.WasResumableInitiate).Should().ContainSingle().Which;
        initiate.Header("X-Upload-Content-Type").Should().Be("text/plain");
        initiate.Header("X-Upload-Content-Length").Should().Be(PartSize.ToString(CultureInfo.InvariantCulture));

        var metadata = JsonDocument.Parse(initiate.Body).RootElement;
        metadata.GetProperty("name").GetString().Should().Be("big.bin");
        metadata.GetProperty("parents").EnumerateArray().Select(p => p.GetString()).Should().Equal(RootId);
        metadata.GetProperty("mimeType").GetString().Should().Be("text/plain");
        metadata.GetProperty("modifiedTime").GetString().Should().Be("2026-03-04T05:06:07.000Z");

        State(session).GetProperty("uri").GetString().Should().Be(SessionUri);
    }

    /// <summary>With no declared size there is nothing to put in <c>X-Upload-Content-Length</c>, and Drive is
    /// told the total only at completion.</summary>
    [Fact]
    public async Task BeginUploadAsync_without_a_declared_size_sends_no_upload_length()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var initiate = handler.RequestsMatching(GoogleDriveTestClient.WasResumableInitiate).Single();
        initiate.Header("X-Upload-Content-Length").Should().BeNull();
        initiate.Header("X-Upload-Content-Type").Should().Be("application/octet-stream");
    }

    // ---- session URI --------------------------------------------------------

    /// <summary>A relative <c>Location</c> is resolved against the initiate's own endpoint — and what comes
    /// out is then held to the same rule as any other: absolute HTTPS (the check OneDrive's session got in
    /// M10, <c>GraphJson.IsUploadUrl</c>).</summary>
    [Fact]
    public async Task BeginUploadAsync_resolves_a_relative_location_against_the_endpoint()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot()
            .On(GoogleDriveTestClient.IsResumableInitiate, _ => SessionAt("/upload/drive/v3/files?uploadType=resumable&upload_id=rel-1", UriKind.Relative));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var initiate = handler.RequestsMatching(GoogleDriveTestClient.WasResumableInitiate).Single();
        var uri = new Uri(State(session).GetProperty("uri").GetString()!);
        uri.IsAbsoluteUri.Should().BeTrue();
        uri.Scheme.Should().Be(Uri.UriSchemeHttps);
        uri.Authority.Should().Be(initiate.Uri.Authority, "a relative Location names a path on the host that answered");
        uri.PathAndQuery.Should().Be("/upload/drive/v3/files?uploadType=resumable&upload_id=rel-1");
    }

    /// <summary>The session URI is where every later chunk of the caller's bytes is sent, bearer token and
    /// all. A plain-HTTP one is refused at the source rather than trusted with the upload — as a provider
    /// fault (the answer made no sense), which is what an unavailable provider already is to Core.</summary>
    [Fact]
    public async Task BeginUploadAsync_refuses_a_location_that_is_not_https()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot()
            .On(GoogleDriveTestClient.IsResumableInitiate, _ => SessionAt("http://upload.example.test/resumable/session-1", UriKind.Absolute));

        await using var adapter = Adapter(handler);

        var act = async () => await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.RequestsMatching(r => r.Method == HttpMethod.Put).Should().BeEmpty("nothing is sent to a session URI that failed the check");
    }

    /// <summary>A persisted state whose URI is not absolute HTTPS cannot name a live Drive session: it is
    /// a session lost (Core starts the upload over), and nothing is sent to it.</summary>
    [Theory]
    [InlineData("http://upload.example.test/resumable/session-1")]
    [InlineData("/upload/drive/v3/files?upload_id=rel-1")]
    [InlineData("upload.example.test/resumable/session-1")]
    [InlineData("ftp://upload.example.test/resumable/session-1")]
    public async Task Resume_of_a_state_whose_uri_is_not_absolute_https_is_a_lost_session(string uri)
    {
        var handler = Script().AcceptChunks(Aligned);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        var tampered = state.Replace($"\"uri\":\"{SessionUri}\"", $"\"uri\":\"{uri}\"", StringComparison.Ordinal);
        tampered.Should().NotBe(state);
        var before = handler.Requests.Count;

        var act = async () => await adapter.ResumeUploadAsync(tampered, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
        handler.Requests.Count.Should().Be(before);
    }

    [Fact]
    public async Task Resume_of_a_state_with_an_https_uri_round_trips_it()
    {
        var handler = Script().AcceptChunks(Aligned);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);

        State(resumed).GetProperty("uri").GetString().Should().Be(SessionUri);
    }

    private static HttpResponseMessage SessionAt(string location, UriKind kind)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") };
        response.Headers.Location = new Uri(location, kind);
        return response;
    }

    // ---- parts --------------------------------------------------------------

    [Fact]
    public async Task WritePartAsync_sends_aligned_chunks_and_carries_the_remainder_as_the_tail()
    {
        var payload = TestBytes(PartSize, seed: 11);
        var handler = Script().AcceptChunks(Aligned);

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var content = new EofRecordingStream(payload);
        var result = await session.WritePartAsync(1, content, payload.Length, Ct);

        result.Should().Be(new PartResult(1, PartSize, null));
        content.ReadToEof.Should().BeTrue("Core's hashing stream finalises the part hash on the zero-length read");

        var puts = SessionPuts(handler);
        puts.Should().HaveCount(2, "5 MiB of aligned bytes at 4 MiB a chunk");
        puts[0].ContentRange.Should().Be("bytes 0-4194303/*");
        puts[0].Body.Should().Equal(payload[..ChunkSize]);
        puts[1].ContentRange.Should().Be("bytes 4194304-5242879/*");
        puts[1].Body.Should().Equal(payload[ChunkSize..Aligned]);

        session.BytesAccepted.Should().Be(PartSize, "the tail is accepted from Core even though Drive does not hold it yet");
        session.NextPartNumber.Should().Be(2);
        State(session).GetProperty("sent").GetInt64().Should().Be(Aligned);
    }

    [Fact]
    public async Task WritePartAsync_refuses_a_part_out_of_order()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(2, new MemoryStream(new byte[16]), 16, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("expected part 1");
        SessionPuts(handler).Should().BeEmpty();
    }

    /// <summary>A content stream that ends early is the caller's problem, reported as a length mismatch.
    /// Nothing about the session moves: Core re-sends the same part number at the same boundary, and the
    /// probe on the next resume reconciles whatever Drive did take.</summary>
    [Fact]
    public async Task WritePartAsync_with_a_short_content_stream_leaves_the_session_at_the_same_boundary()
    {
        var handler = Script();

        // Drive answers honestly: it committed only the bytes the truncated body actually carried.
        handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(300_000));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[300_000]), ChunkSize, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
    }

    /// <summary>The same, for a part too small to reach the grid at all: nothing is PUT, and the mismatch is
    /// found when the tail comes up short.</summary>
    [Fact]
    public async Task WritePartAsync_reports_a_short_part_that_never_reaches_a_chunk()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10]), 100_000, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
        SessionPuts(handler).Should().BeEmpty();
        session.BytesAccepted.Should().Be(0);
    }

    /// <summary>A chunk carries the caller's forward-only body, so it can never be replayed: it enters the
    /// pipeline with the retry switched off even though the same pipeline would gladly retry a 503 on a
    /// metadata call (DS §5.3). Core re-sends the part instead.</summary>
    [Fact]
    public async Task A_5xx_on_a_chunk_is_not_retried()
    {
        var handler = Script();
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Error(HttpStatusCode.ServiceUnavailable, "backendError"));

        await using var adapter = Adapter(handler, Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 12)), PartSize, Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        SessionPuts(handler).Should().ContainSingle();
    }

    /// <summary>A session URI Drive no longer knows is neither an outage nor corruption: nobody can ever
    /// resume it, so Core tears the upload down and answers 410 <c>UploadExpired</c> (DS §6.2).</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_lost_session_on_a_chunk_is_StorageSessionLostException(HttpStatusCode status)
    {
        var handler = Script();
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Error(status));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 13)), PartSize, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    /// <summary>A committed range that is not the one the chunk just filled means the session and the
    /// provider disagree about where the object ends — never something to paper over.</summary>
    [Fact]
    public async Task A_chunk_Drive_only_partly_committed_fails_the_part()
    {
        var handler = Script();
        handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(1024));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 14)), PartSize, Ct);

        (await act.Should().ThrowAsync<StorageUnavailableException>()).Which.Message.Should().Contain("committed");
        session.BytesAccepted.Should().Be(0);
    }

    // ---- rewind -------------------------------------------------------------

    /// <summary>The ordinary resume: Drive holds exactly what the index recorded, so the probe confirms the
    /// boundary and the rewind costs one request and changes nothing.</summary>
    [Fact]
    public async Task RewindAsync_to_the_recorded_boundary_is_a_probe_and_a_no_op()
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        var probe = SessionPuts(handler).Last();
        probe.ContentRange.Should().Be("bytes */*", "this session never declared a total");
        probe.BodyLength.Should().Be(0);

        resumed.BytesAccepted.Should().Be(PartSize);
        resumed.NextPartNumber.Should().Be(2);
    }

    /// <summary>When the session DID declare a size, the probe quotes it — Drive is told the same total it
    /// was given at the initiate.</summary>
    [Fact]
    public async Task The_probe_quotes_a_declared_total()
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned, total: PartSize);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        SessionPuts(handler).Last().ContentRange.Should().Be($"bytes */{PartSize}");
    }

    /// <summary>ADR-0017's crash window, closed the way only Drive can: the provider is one chunk ahead of
    /// the index because the commit was lost, so instead of abandoning the upload the session skips the bytes
    /// the client is about to re-send. They are still READ from the caller — Core's hashing stream has to see
    /// every byte of the object — and simply not forwarded a second time.</summary>
    [Fact]
    public async Task RewindAsync_skips_ahead_when_Drive_holds_a_chunk_the_index_never_recorded()
    {
        const int Extra = 256 * 1024;
        const int Committed = Aligned + Extra;
        const int Dropped = Extra - Tail;

        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Committed);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        resumed.BytesAccepted.Should().Be(PartSize, "the index's position is still the truth about what Core has hashed");
        resumed.NextPartNumber.Should().Be(2);
        State(resumed).GetProperty("skip").GetInt64().Should().Be(Extra);
        State(resumed).GetProperty("sent").GetInt64().Should().Be(Committed);

        // The re-sent part. Its first (Extra - tail) bytes are the ones Drive already took.
        var payload = TestBytes(512 * 1024, seed: 15);
        handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(Committed + (256 * 1024)));

        var content = new EofRecordingStream(payload);
        await resumed.WritePartAsync(2, content, payload.Length, Ct);

        content.ReadToEof.Should().BeTrue("the skipped bytes are read from the caller, only not sent");

        var put = SessionPuts(handler).Last();
        put.ContentRange.Should().Be($"bytes {Committed}-{Committed + (256 * 1024) - 1}/*");
        put.Body.Should().Equal(payload[Dropped..(Dropped + (256 * 1024))]);

        State(resumed).GetProperty("skip").GetInt64().Should().Be(0, "the skip is spent by the part that re-sent those bytes");
    }

    /// <summary>The whole round trip for an object whose DECLARED size lands exactly on the 256 KiB grid —
    /// 8 MiB, 256 MiB, 1 GiB, every "round" file a client uploads. Core re-hydrates and rewinds on EVERY
    /// request, so the last part and the completion are separated by a serialise / resume / rewind; a session
    /// that let a chunk quote the total would have finished the object during the part write and met a spent
    /// session URI here. Nothing but <c>CompleteAsync</c> may declare the total.</summary>
    [Fact]
    public async Task An_aligned_declared_total_completes_after_a_rehydration()
    {
        var payload = TestBytes(Aligned, seed: 51);
        var handler = Script().AcceptChunks(Aligned);

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);
            state = live.Serialize();
        }

        SessionPuts(handler).Select(put => put.ContentRange).Should().Equal(
            ["bytes 0-4194303/*", "bytes 4194304-5242879/*"],
            "even the chunk carrying the object's last byte quotes '*', or the object would be finished here");

        // The probe Core's rewind issues, then the completion — two more requests, a rehydration apart.
        handler.On(GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri), _ => Scripted.Incomplete(Aligned));
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-aligned", "big.bin", size: Aligned)));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        await resumed.RewindAsync(Aligned, 2, Ct);

        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        result.Size.Should().Be(Aligned);
        GoogleDriveRefs.FromRef(result.Ref).Should().Be("id-aligned");
        SessionPuts(handler).Last().ContentRange.Should().Be($"bytes */{Aligned}");
    }

    /// <summary>The far end of ADR-0017's window: the completing PUT landed and its answer was lost, so on the
    /// next request the probe finds the object already finished. Drive answers a status query on a completed
    /// upload with the resource, and the session adopts it — a good upload must never be reported as corrupt.</summary>
    [Fact]
    public async Task A_probe_that_finds_the_upload_already_complete_adopts_it()
    {
        var payload = TestBytes(Aligned, seed: 52);
        var handler = Script().AcceptChunks(Aligned);

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);
            state = live.Serialize();
        }

        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-already-there", "big.bin", size: Aligned)));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        await resumed.RewindAsync(Aligned, 2, Ct);

        resumed.BytesAccepted.Should().Be(Aligned, "the rewind still lands on the position Core asked for");
        resumed.NextPartNumber.Should().Be(2);

        var before = handler.Requests.Count;
        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        GoogleDriveRefs.FromRef(result.Ref).Should().Be("id-already-there");
        result.Size.Should().Be(Aligned);
        handler.Requests.Count.Should().Be(before, "the session URI is spent; asking it again would 404");
    }

    /// <summary>A part cannot be written once the probe has found the object finished — that is Core and the
    /// provider disagreeing about whether the upload is over, and the answer is never "send more bytes".</summary>
    [Fact]
    public async Task A_session_the_probe_found_complete_refuses_another_part()
    {
        var payload = TestBytes(Aligned, seed: 53);
        var handler = Script().AcceptChunks(Aligned);

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);
            state = live.Serialize();
        }

        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-already-there", "big.bin", size: Aligned)));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        await resumed.RewindAsync(Aligned, 2, Ct);

        var act = async () => await resumed.WritePartAsync(2, new MemoryStream(new byte[8]), 8, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("already completed");
    }

    /// <summary>A part re-sent SHORTER than the one whose bytes the provider took. The client re-sends the
    /// same part on every provider, so this needs an S3-kind session picking its own sizes to reach — but the
    /// aligner would raise an <see cref="ArgumentOutOfRangeException"/> for it, and an adapter may only ever
    /// throw <see cref="StorageException"/> (DS §5.4).</summary>
    [Fact]
    public async Task A_part_too_short_to_cover_the_skip_is_a_StorageException()
    {
        const int Extra = 256 * 1024;

        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned + Extra);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        var before = handler.Requests.Count;
        var act = async () => await resumed.WritePartAsync(2, new MemoryStream(new byte[1000]), 1000, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("too short");
        handler.Requests.Count.Should().Be(before, "nothing went out");
    }

    /// <summary>The case a rewind cannot fix: Drive holds FEWER bytes than the index recorded, so the hash
    /// state describes bytes that are not there. Fail closed — Core answers 409 <c>UploadCorrupted</c>.</summary>
    [Fact]
    public async Task RewindAsync_throws_when_Drive_holds_less_than_the_index_recorded()
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: 1024 * 1024);
        await using var owner = adapter;
        await using var resumed = session;

        var act = async () => await resumed.RewindAsync(PartSize, 2, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("fewer bytes");
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_lost_session_on_the_probe_is_StorageSessionLostException(HttpStatusCode status)
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probe: _ => Scripted.Error(status));
        await using var owner = adapter;
        await using var resumed = session;

        var act = async () => await resumed.RewindAsync(PartSize, 2, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    /// <summary>The same narrowing S3's session applies (DS §6.2): the serialised state describes exactly one
    /// boundary, and Core always asks for that one. Anything else is a position this session cannot account
    /// for, refused before a single request goes out.</summary>
    [Fact]
    public async Task RewindAsync_to_a_boundary_other_than_the_serialised_one_throws()
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned);
        await using var owner = adapter;
        await using var resumed = session;

        var before = handler.Requests.Count;
        var act = async () => await resumed.RewindAsync(Aligned, 2, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("unreachable boundary");
        handler.Requests.Count.Should().Be(before, "the state settles it; Drive is not asked");
    }

    // ---- complete -----------------------------------------------------------

    [Fact]
    public async Task CompleteAsync_sends_the_tail_and_reports_the_resource()
    {
        const string Md5 = "5d41402abc4b2a76b9719d911017c592";
        const string Sha = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

        var payload = TestBytes(PartSize, seed: 16);
        var handler = Script().AcceptChunks(Aligned);
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: PartSize, md5: Md5, sha256: Sha)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        var final = SessionPuts(handler).Last();
        final.ContentRange.Should().Be($"bytes {Aligned}-{PartSize - 1}/{PartSize}");
        final.Body.Should().Equal(payload[Aligned..]);

        GoogleDriveRefs.FromRef(result.Ref).Should().Be("id-big");
        result.Size.Should().Be(PartSize);
        result.Md5.Should().Be(Md5);
        result.Sha256.Should().Be(Sha);
        result.ProviderHash.Should().Be(Md5);
        result.ProviderHashKind.Should().Be("md5");
        result.ETag.Should().BeNull();
    }

    /// <summary>A part whose bytes all landed on the grid leaves no tail, and Drive is then told the total
    /// with an empty request — the same status probe, doubling as "finish it".</summary>
    [Fact]
    public async Task CompleteAsync_with_an_empty_tail_sends_the_total_and_nothing_else()
    {
        var payload = TestBytes(Aligned, seed: 17);
        var handler = Script().AcceptChunks(Aligned);
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: Aligned)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        var final = SessionPuts(handler).Last();
        final.ContentRange.Should().Be($"bytes */{Aligned}");
        final.BodyLength.Should().Be(0);
        result.Size.Should().Be(Aligned);
        result.ProviderHashKind.Should().BeNull("Drive reported no md5Checksum");
    }

    [Fact]
    public async Task A_zero_byte_upload_completes_with_one_empty_put()
    {
        var handler = Script();
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-empty", "big.bin", size: 0)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: 0, new PutOptions(), Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        var puts = SessionPuts(handler);
        puts.Should().ContainSingle();
        puts[0].ContentRange.Should().Be("bytes */0");
        puts[0].BodyLength.Should().Be(0);
        result.Size.Should().Be(0);
    }

    [Fact]
    public async Task CompleteAsync_refuses_a_size_that_is_not_what_was_uploaded()
    {
        var payload = TestBytes(PartSize, seed: 18);
        var handler = Script().AcceptChunks(Aligned);
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: 7)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("size");
    }

    /// <summary>Completing while the provider is still ahead of the index would commit bytes Core never
    /// hashed. The skip has to be spent by the part that re-sends them first.</summary>
    [Fact]
    public async Task CompleteAsync_refuses_to_finish_while_a_skip_is_outstanding()
    {
        var handler = Script().AcceptChunks(Aligned);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned + (256 * 1024));
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        var act = async () => await resumed.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("ahead of");
    }

    // ---- abort --------------------------------------------------------------

    [Fact]
    public async Task AbortAsync_deletes_the_session_once()
    {
        var handler = Script();
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, SessionUri), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        await session.AbortAsync(Ct);
        await session.AbortAsync(Ct);

        handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Delete, SessionUri)).Should().ContainSingle();
    }

    /// <summary>Drive keeps no partial object, so a session URI it will not delete leaks nothing but itself
    /// and expires on its own. An abort that cannot reach the provider must not fail the caller's
    /// teardown.</summary>
    [Fact]
    public async Task AbortAsync_ignores_a_refusal()
    {
        var handler = Script();
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, SessionUri), _ => Scripted.Error(HttpStatusCode.NotFound));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        var act = async () => await session.AbortAsync(Ct);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_aborted_session_can_no_longer_be_used()
    {
        var handler = Script();
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, SessionUri), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);
        await session.AbortAsync(Ct);

        var write = async () => await session.WritePartAsync(1, new MemoryStream(new byte[8]), 8, Ct);
        var serialize = session.Serialize;

        await write.Should().ThrowAsync<StorageException>();
        serialize.Should().Throw<StorageException>();
    }

    private static IReadOnlyList<RecordedRequest> SessionPuts(ScriptedHandler handler) =>
        handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Put, SessionUri));
}

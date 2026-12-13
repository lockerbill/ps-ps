using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using static Psps.Adapters.Contract.OneDrive.OneDriveSession;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Microsoft Graph's resumable upload session on the wire (DS §6.2, §7.4): the
/// <c>createUploadSession</c> POST, the 320 KiB-aligned fragment PUTs and the tail they leave behind, the
/// <c>GET uploadUrl</c> probe <see cref="IUploadSession.RewindAsync"/> reconciles ADR-0017's crash window
/// with, and the completing PUT that turns the session into a driveItem.
///
/// <para>Graph cannot be reached from the contract suite without a live account, so the
/// <see cref="ScriptedHandler"/> is where the protocol is pinned: every assertion here is about the exact
/// bytes, the exact <c>Content-Range</c> and the ABSENCE of an <c>Authorization</c> header that went
/// out.</para></summary>
public sealed class OneDriveUploadSessionTests
{
    private const string QuickXor = "cXVpY2t4b3JoYXNoISE=";

    private static readonly DateTimeOffset Modified = DateTimeOffset.Parse("2026-03-04T05:06:07Z", CultureInfo.InvariantCulture);

    /// <summary>A total big enough for the provider to legitimately be AHEAD of what the index recorded:
    /// every fragment's <c>Content-Range</c> carries the total, so a committed offset past it could never
    /// happen. 20 MiB, itself on the 320 KiB grid.</summary>
    private const int Big = 20 * 1024 * 1024;

    // ---- begin --------------------------------------------------------------

    /// <summary>Graph's fragment <c>Content-Range</c> must carry the object's total on every request, which
    /// an upload of unknown size can never supply. Placement filters such a partition out before it gets
    /// here (<see cref="AdapterCapabilities.RequiresUploadLength"/>, ADR-0023); this is the backstop, and it
    /// costs nothing — not one request goes out.</summary>
    [Fact]
    public async Task BeginUploadAsync_without_a_declared_total_is_refused_before_any_request()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.BeginUploadAsync(TargetPath, totalLength: null, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageNotSupportedException>();
        handler.Requests.Should().BeEmpty("the size is settled locally; Graph is never asked");
    }

    [Fact]
    public async Task BeginUploadAsync_creates_an_upload_session_and_keeps_its_url()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions("text/plain", Modified), Ct);

        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
        session.SupportsUnorderedParts.Should().BeFalse("the running hash of DS §6.2 is only defined in order");

        var initiate = handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Post, ":/createUploadSession"))
            .Should().ContainSingle().Which;
        OneDriveTestClient.Decoded(initiate.Uri).Should().EndWith("/root:/ps-ps/big.bin:/createUploadSession");

        var item = OneDriveTestClient.Json(initiate.Body).GetProperty("item");
        item.GetProperty("@microsoft.graph.conflictBehavior").GetString().Should().Be("replace");
        item.GetProperty("name").GetString().Should().Be("big.bin");
        item.GetProperty("fileSystemInfo").GetProperty("lastModifiedDateTime").GetString().Should().Be("2026-03-04T05:06:07.000Z");

        State(session).GetProperty("url").GetString().Should().Be(UploadUrl);
    }

    /// <summary>The upload URL is a pre-authenticated credential and every byte of the object goes to it, so
    /// it has to be an absolute HTTPS URI. Anything else — a downgraded scheme from a compromised front door,
    /// a relative path — would put the object on the wire in plaintext, or somewhere nobody chose.</summary>
    [Theory]
    [InlineData("http://upload.example.test/graph/session-1", "a plaintext scheme")]
    [InlineData("/graph/session-1", "a relative URL")]
    [InlineData("", "no URL at all")]
    public async Task BeginUploadAsync_refuses_an_upload_url_that_is_not_absolute_https(string url, string why)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            IsCreateSession,
            _ => Scripted.Json($"{{\"uploadUrl\":{Scripted.Quote(url)},\"expirationDateTime\":\"2026-09-22T00:00:00Z\"}}"));

        await using var adapter = Adapter(handler);

        var act = async () => await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>(why)).Which.Message.Should().Contain("upload URL");
    }

    // ---- fragments ----------------------------------------------------------

    [Fact]
    public async Task WritePartAsync_sends_aligned_fragments_and_carries_the_remainder_as_the_tail()
    {
        var payload = TestBytes(PartSize, seed: 11);
        var handler = Script().AcceptFragments(0, Aligned, PartSize);

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var content = new EofRecordingStream(payload);
        var result = await session.WritePartAsync(1, content, payload.Length, Ct);

        result.Should().Be(new PartResult(1, PartSize, null));
        content.ReadToEof.Should().BeTrue("Core's hashing stream finalises the part hash on the zero-length read");

        var puts = handler.UploadPuts();
        puts.Should().HaveCount(2, "5 MiB of aligned bytes at 3.125 MiB a fragment");
        puts[0].ContentRange.Should().Be($"bytes 0-{FragmentSize - 1}/{PartSize}");
        puts[0].Body.Should().Equal(payload[..FragmentSize]);
        puts[1].ContentRange.Should().Be($"bytes {FragmentSize}-{Aligned - 1}/{PartSize}");
        puts[1].Body.Should().Equal(payload[FragmentSize..Aligned]);

        foreach (var put in puts)
        {
            put.Header("Authorization").Should().BeNull("the upload URL is pre-authenticated; Graph answers 401 to a bearer token");
            (put.BodyLength % Alignment).Should().Be(0, "every fragment but the last is a multiple of 320 KiB");
            put.BodyLength.Should().BeLessThanOrEqualTo(FragmentSize);
        }

        session.BytesAccepted.Should().Be(PartSize, "the tail is accepted from Core even though Graph does not hold it yet");
        session.NextPartNumber.Should().Be(2);
        State(session).GetProperty("sent").GetInt64().Should().Be(Aligned);
    }

    /// <summary>A fragment's body is the caller's stream, so the attempt timeout must not cover it: a slow
    /// line takes as long as it needs. This fails if the fragment send is ever put under the timeout
    /// (<c>carriesCallerBody</c> dropped). On a fake clock: the body's first read moves it past twice the
    /// attempt timeout.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_slow_fragment_body_is_not_cut_off_by_the_attempt_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var attempt = TimeSpan.FromMinutes(1);
        var payload = TestBytes(Alignment, seed: 91);
        var total = 2L * Alignment;
        var handler = Script().AcceptFragments(0, Alignment, total);

        await using var adapter = OneDriveTestClient.Adapter(
            handler,
            resilience: OneDriveTestClient.NoResilience with { AttemptTimeout = attempt },
            limits: Limits,
            clientTimeProvider: time);
        await using var session = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions(), ct);

        await session.WritePartAsync(1, new SlowStream(payload, time, attempt * 2, firstReadOnly: true), payload.Length, ct);

        handler.UploadPuts().Should().ContainSingle().Which.Body.Should().Equal(payload);
    }

    [Fact]
    public async Task WritePartAsync_refuses_a_part_out_of_order()
    {
        var handler = Script();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(2, new MemoryStream(new byte[16]), 16, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("expected part 1");
        handler.UploadPuts().Should().BeEmpty();
    }

    /// <summary>A content stream that ends early is the caller's problem, reported as a length mismatch.
    /// Nothing about the session moves: Core re-sends the same part number at the same boundary, and the
    /// probe on the next resume reconciles whatever Graph did take.</summary>
    [Fact]
    public async Task WritePartAsync_with_a_short_content_stream_leaves_the_session_at_the_same_boundary()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(300_000, PartSize));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[300_000]), FragmentSize, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
    }

    /// <summary>A fragment carries the caller's forward-only body, so it can never be replayed: it enters
    /// the pipeline with the retry switched off even though the same pipeline would gladly retry a 503 on a
    /// metadata call (DS §5.3). Core re-sends the part instead.</summary>
    [Fact]
    public async Task A_5xx_on_a_fragment_is_not_retried()
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Put), _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));

        await using var adapter = Adapter(handler, Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 12)), PartSize, Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.UploadPuts().Should().ContainSingle("a body is never replayed");
    }

    /// <summary>An upload URL Graph no longer knows is neither an outage nor corruption: nobody can ever
    /// resume it, so Core tears the upload down and answers 410 <c>UploadExpired</c> (DS §6.2).</summary>
    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Gone)]
    public async Task A_lost_session_on_a_fragment_is_StorageSessionLostException(HttpStatusCode status)
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Put), _ => OneDriveTestClient.GraphError(status, "itemNotFound"));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 13)), PartSize, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    /// <summary>Graph answers <c>416</c> when the fragment's range is behind what it already holds — the
    /// crash window seen from the other side. Nothing here can fix it, and nothing here should try: the part
    /// fails, and the <see cref="IUploadSession.RewindAsync"/> on the next resume reconciles the boundary.
    /// A plain <see cref="StorageException"/> on purpose — neither a lost session nor an outage.</summary>
    [Fact]
    public async Task A_416_on_a_fragment_is_left_for_the_next_rewind_to_reconcile()
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Put), _ => OneDriveTestClient.GraphError(HttpStatusCode.RequestedRangeNotSatisfiable));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 14)), PartSize, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("already holds");
        session.BytesAccepted.Should().Be(0, "nothing about the session moved");
    }

    /// <summary>The whole 416 loop, end to end: the fragment fails, the session does not move, and the
    /// rewind on the next resume discovers that Graph holds those bytes after all and skips them. What the
    /// client re-sends is the same part; what goes on the wire is only the bytes the provider is missing.</summary>
    [Fact]
    public async Task A_416_then_a_rewind_re_sends_only_the_bytes_the_provider_does_not_hold()
    {
        const int Held = FragmentSize;

        var payload = TestBytes(PartSize, seed: 20);
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => OneDriveTestClient.GraphError(HttpStatusCode.RequestedRangeNotSatisfiable));

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Big, new PutOptions(), Ct))
        {
            var refused = async () => await live.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);
            await refused.Should().ThrowAsync<StorageException>();

            live.BytesAccepted.Should().Be(0, "a 416 moves nothing; Core re-sends the same part");
            state = live.Serialize();
        }

        // Graph did take that first fragment — the 416 was its way of saying so.
        handler.On(IsUpload(HttpMethod.Get), _ => Status(Held, Big));
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Aligned, Big));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        await resumed.RewindAsync(0, 1, Ct);

        State(resumed).GetProperty("skip").GetInt64().Should().Be(Held);

        var content = new EofRecordingStream(payload);
        await resumed.WritePartAsync(1, content, payload.Length, Ct);

        content.ReadToEof.Should().BeTrue("Core's hashing stream still observes every byte of the part");

        var put = handler.UploadPuts().Last();
        put.ContentRange.Should().Be($"bytes {Held}-{Aligned - 1}/{Big}");
        put.Body.Should().Equal(payload[Held..Aligned], "only the bytes Graph was missing went back up");
        State(resumed).GetProperty("skip").GetInt64().Should().Be(0);
    }

    /// <summary>A fragment that Graph took only part of means the session and the provider disagree about
    /// where the object ends — never something to paper over.</summary>
    [Fact]
    public async Task A_fragment_Graph_only_partly_took_fails_the_part()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(1024, PartSize));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(PartSize, seed: 15)), PartSize, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("expects");
        session.BytesAccepted.Should().Be(0);
    }

    /// <summary>End to end through the real <see cref="HttpClient"/>: a fragment refused with a 10 MiB body
    /// (a misbehaving proxy, say) is read only up to the error cap — asserted on the bytes the scripted
    /// stream actually handed out — and Graph's code, which closes well inside the cap, still decides what
    /// the failure maps to.</summary>
    [Fact]
    public async Task An_upload_session_fragment_error_with_a_10_MiB_body_reads_at_most_the_cap()
    {
        const int Cap = OneDriveResilienceOptions.DefaultMaxErrorBodyBytes;
        var json = "{\"error\":{\"code\":\"activityLimitReached\",\"message\":\"refused\"}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var total = 2L * Alignment;
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) });

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(Alignment, seed: 3)), Alignment, Ct);

        (await act.Should().ThrowAsync<StorageRateLimitedException>("the code, not just the 400, decided this"))
            .Which.ProviderMessage.Should().Be("refused");
        counting.BytesRead.Should().BeLessThanOrEqualTo(
            Cap + 128 * 1024,
            "at most the cap, plus at most one read-buffer's worth the reader had already asked for");
    }

    // ---- adoption -----------------------------------------------------------

    /// <summary>The ordinary path for every object whose size lands on the 320 KiB grid — 5 MiB, 100 MiB,
    /// 1 GiB. Graph is told the total on every fragment, so the fragment carrying the last byte FINISHES the
    /// object and answers <c>201</c> with the driveItem. The session adopts it, and
    /// <see cref="IUploadSession.CompleteAsync"/> reports it without asking a URL that is now spent.</summary>
    [Fact]
    public async Task A_fragment_answered_with_a_driveItem_is_adopted_and_completes_without_another_request()
    {
        var payload = TestBytes(Aligned, seed: 16);
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(FragmentSize, Aligned));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01ADOPTED", "big.bin", size: Aligned, quickXor: QuickXor, eTag: "\"etag-1\""),
                HttpStatusCode.Created));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct);

        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        session.BytesAccepted.Should().Be(Aligned);
        handler.UploadPuts().Last().ContentRange.Should().Be($"bytes {FragmentSize}-{Aligned - 1}/{Aligned}");

        var before = handler.Requests.Count;
        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        handler.Requests.Count.Should().Be(before, "the upload URL is spent; asking it again would 404");
        OneDriveRefs.FromRef(result.Ref).Should().Be("01ADOPTED");
        result.Size.Should().Be(Aligned);
        result.ProviderHash.Should().Be(QuickXor);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        result.ETag.Should().Be("\"etag-1\"");
    }

    /// <summary>The upload URL is a host Graph picked, not <c>graph.microsoft.com</c>, so a 2xx that is not
    /// Graph's JSON is a real answer to meet: an empty <c>201</c>, a proxy's error page, a captive portal.
    /// It must fail the part as a <see cref="StorageException"/> and adopt nothing — an unparsed body would
    /// be stored in the state and blow up later in <see cref="IUploadSession.Serialize"/>, which Core calls
    /// outside any mapping.</summary>
    [Theory]
    [InlineData("", "an empty 201")]
    [InlineData("<html><body>Sign in to the hotel wifi</body></html>", "a captive portal's page")]
    [InlineData("{\"status\":\"ok\"}", "JSON that is not a driveItem")]
    public async Task A_fragment_answered_2xx_with_a_body_that_is_not_a_driveItem_fails_the_part(string body, string why)
    {
        // On the LAST fragment, where an adoption is otherwise legitimate — so what this fact catches is the
        // unreadable body and nothing else.
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(FragmentSize, Aligned));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent(body) });

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(TestBytes(Aligned, seed: 21)), Aligned, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>(why)).Which;
        thrown.GetType().Should().Be(typeof(StorageException), "a 2xx that cannot be read is neither an outage nor a lost session");

        session.BytesAccepted.Should().Be(0);
        State(session).GetProperty("item").ValueKind.Should().Be(JsonValueKind.Null, "nothing was adopted");
    }

    /// <summary>An adopted session has an object ON the drive already, so there is nothing to cancel: the
    /// upload URL is spent, and a DELETE against it is at best a no-op. The temp object left behind is
    /// <c>upload-cleanup</c>'s to sweep.</summary>
    [Fact]
    public async Task AbortAsync_after_an_adoption_sends_nothing()
    {
        var handler = AdoptedScript();

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(TestBytes(Aligned, seed: 22)), Aligned, Ct);

        var before = handler.Requests.Count;
        await session.AbortAsync(Ct);

        handler.Requests.Count.Should().Be(before, "the object exists; the upload URL is not ours to DELETE");
        handler.RequestsMatching(WasUpload(HttpMethod.Delete)).Should().BeEmpty();
    }

    /// <summary>A part cannot be written once a fragment has finished the object — that is Core and the
    /// provider disagreeing about whether the upload is over, and the answer is never "send more
    /// bytes".</summary>
    [Fact]
    public async Task A_session_whose_object_is_already_finished_refuses_another_part()
    {
        var handler = AdoptedScript();

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(TestBytes(Aligned, seed: 17)), Aligned, Ct);

        var act = async () => await session.WritePartAsync(2, new MemoryStream(new byte[8]), 8, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("already completed");
    }

    /// <summary>Core re-hydrates and rewinds on EVERY request, so the adopting fragment and the completion
    /// are separated by a serialise / resume / rewind. The rewind must NOT probe a URL Graph has already
    /// spent — that would answer 404 and turn a finished upload into a lost session.</summary>
    [Fact]
    public async Task RewindAsync_on_an_adopted_session_asks_the_provider_nothing()
    {
        var handler = AdoptedScript();

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(TestBytes(Aligned, seed: 18)), Aligned, Ct);
            state = live.Serialize();
        }

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);

        var before = handler.Requests.Count;
        await resumed.RewindAsync(Aligned, 2, Ct);
        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        handler.Requests.Count.Should().Be(before, "neither the rewind nor the completion touches a spent URL");
        OneDriveRefs.FromRef(result.Ref).Should().Be("01ADOPTED");
        result.Size.Should().Be(Aligned);
    }

    // ---- rewind -------------------------------------------------------------

    /// <summary>The ordinary resume: Graph holds exactly what the index recorded, so the probe confirms the
    /// boundary and the rewind costs one request and changes nothing.</summary>
    [Fact]
    public async Task RewindAsync_to_the_recorded_boundary_is_a_probe_and_a_no_op()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        var probe = handler.RequestsMatching(WasUpload(HttpMethod.Get)).Should().ContainSingle().Which;
        probe.BodyLength.Should().Be(0);
        probe.Header("Authorization").Should().BeNull("the upload URL is pre-authenticated");

        resumed.BytesAccepted.Should().Be(PartSize);
        resumed.NextPartNumber.Should().Be(2);
    }

    /// <summary>ADR-0017's crash window, closed the way Drive closes it: the provider is one fragment ahead
    /// of the index because the commit was lost, so instead of abandoning the upload the session skips the
    /// bytes the client is about to re-send. They are still READ from the caller — Core's hashing stream has
    /// to see every byte of the object — and simply not forwarded a second time.</summary>
    [Fact]
    public async Task RewindAsync_skips_ahead_when_Graph_holds_a_fragment_the_index_never_recorded()
    {
        const int Committed = Aligned + Alignment;
        const int Dropped = Alignment - Tail;
        const int Resent = 2 * Alignment;

        var handler = Script().AcceptFragments(0, Aligned, Big);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Committed, total: Big);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        resumed.BytesAccepted.Should().Be(PartSize, "the index's position is still the truth about what Core has hashed");
        resumed.NextPartNumber.Should().Be(2);
        State(resumed).GetProperty("skip").GetInt64().Should().Be(Alignment);
        State(resumed).GetProperty("sent").GetInt64().Should().Be(Committed);

        // The re-sent part. Its first (Alignment - Tail) bytes are the ones Graph already took.
        var payload = TestBytes(Resent, seed: 19);
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(Committed + Alignment, Big));

        var content = new EofRecordingStream(payload);
        await resumed.WritePartAsync(2, content, payload.Length, Ct);

        content.ReadToEof.Should().BeTrue("the skipped bytes are read from the caller, only not sent");

        var put = handler.UploadPuts().Last();
        put.ContentRange.Should().Be($"bytes {Committed}-{Committed + Alignment - 1}/{Big}");
        put.Body.Should().Equal(payload[Dropped..(Dropped + Alignment)]);

        State(resumed).GetProperty("skip").GetInt64().Should().Be(0, "the skip is spent by the part that re-sent those bytes");
    }

    /// <summary>The case a rewind cannot fix: Graph holds FEWER bytes than the index recorded, so the hash
    /// state describes bytes that are not there. Fail closed — Core answers 409 <c>UploadCorrupted</c>.</summary>
    [Fact]
    public async Task RewindAsync_throws_when_Graph_holds_less_than_the_index_recorded()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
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
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        var (adapter, session) = await ResumedAsync(handler, probe: _ => OneDriveTestClient.GraphError(status, "itemNotFound"));
        await using var owner = adapter;
        await using var resumed = session;

        var act = async () => await resumed.RewindAsync(PartSize, 2, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    /// <summary>The same narrowing S3's and Drive's sessions apply (DS §6.2): the serialised state describes
    /// exactly one boundary, and Core always asks for that one. Anything else is a position this session
    /// cannot account for, refused before a single request goes out.</summary>
    [Fact]
    public async Task RewindAsync_to_a_boundary_other_than_the_serialised_one_throws()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned);
        await using var owner = adapter;
        await using var resumed = session;

        var before = handler.Requests.Count;
        var act = async () => await resumed.RewindAsync(Aligned, 2, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.GetType().Should().Be(typeof(StorageException));
        thrown.Message.Should().Contain("unreachable boundary");
        handler.Requests.Count.Should().Be(before, "the state settles it; Graph is not asked");
    }

    /// <summary>A part re-sent SHORTER than the one whose bytes the provider took. The client re-sends the
    /// same part on every provider, so this needs an S3-kind session picking its own sizes to reach — but
    /// the aligner would raise an <see cref="ArgumentOutOfRangeException"/> for it, and an adapter may only
    /// ever throw <see cref="StorageException"/> (DS §5.4).</summary>
    [Fact]
    public async Task A_part_too_short_to_cover_the_skip_is_a_StorageException()
    {
        var handler = Script().AcceptFragments(0, Aligned, Big);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned + Alignment, total: Big);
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

    // ---- complete -----------------------------------------------------------

    [Fact]
    public async Task CompleteAsync_sends_the_tail_with_the_real_total_and_reports_the_item()
    {
        var payload = TestBytes(PartSize, seed: 22);
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: PartSize, quickXor: QuickXor, eTag: "\"etag-2\"")));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        var final = handler.UploadPuts().Last();
        final.ContentRange.Should().Be($"bytes {Aligned}-{PartSize - 1}/{PartSize}");
        final.Body.Should().Equal(payload[Aligned..]);
        final.Header("Authorization").Should().BeNull();

        OneDriveRefs.FromRef(result.Ref).Should().Be("01DONE");
        result.Size.Should().Be(PartSize);
        result.Md5.Should().BeNull("Graph never reports an MD5");
        result.ProviderHash.Should().Be(QuickXor);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        result.ETag.Should().Be("\"etag-2\"");
    }

    /// <summary>The completing PUT has its own, longer bound: Graph assembling the object past the ordinary
    /// attempt timeout is waited for, not cut off (review I1 of M10.8). On a fake clock: the answer comes
    /// twice the attempt timeout after the tail landed, well inside the completion bound.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_slow_completing_put_is_not_cut_off_at_the_ordinary_attempt_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var payload = TestBytes(PartSize, seed: 23);
        var bounded = OneDriveTestClient.NoResilience with
        {
            AttemptTimeout = TimeSpan.FromMinutes(1),
            CompleteAttemptTimeout = TimeSpan.FromMinutes(10),
        };

        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        handler.OnAfter(
            IsUpload(HttpMethod.Put),
            time,
            bounded.EffectiveAttemptTimeout * 2,
            _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: PartSize, quickXor: QuickXor)));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: bounded, limits: Limits, clientTimeProvider: time);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, ct);

        var result = await session.CompleteAsync(new CompleteOptions(), ct);

        OneDriveRefs.FromRef(result.Ref).Should().Be("01DONE");
    }

    /// <summary>A personal drive reports <c>sha256Hash</c> and no QuickXor, and that is the hash the session
    /// records — of the kind the partition promised (ADR-0016).</summary>
    [Fact]
    public async Task CompleteAsync_on_a_personal_drive_reports_the_sha256()
    {
        const string Sha = "2CF24DBA5FB0A30E26E83B2AC5B9E29E1B161E5C1FA7425E73043362938B9824";

        var payload = TestBytes(PartSize, seed: 23);
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: PartSize, sha256: Sha)));

        await using var adapter = Adapter(handler, driveType: "personal");
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        result.Sha256.Should().Be(Sha);
        result.ProviderHash.Should().Be(Sha);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.Sha256);
    }

    /// <summary>Graph has no <c>Content-Range</c> for an empty fragment, so the completing PUT for a
    /// zero-byte object carries none — one request, no body, and the object exists.</summary>
    [Fact]
    public async Task A_zero_byte_upload_completes_with_one_empty_put()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Scripted.Json(OneDriveTestClient.ItemJson("01EMPTY", "big.bin", size: 0)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        var puts = handler.UploadPuts();
        puts.Should().ContainSingle();
        puts[0].BodyLength.Should().Be(0);
        puts[0].ContentRange.Should().BeNull("there is no range that describes no bytes");
        result.Size.Should().Be(0);
    }

    [Fact]
    public async Task CompleteAsync_refuses_a_size_that_is_not_what_was_uploaded()
    {
        var payload = TestBytes(PartSize, seed: 24);
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        handler.On(IsUpload(HttpMethod.Put), _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: 7)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("size");
    }

    /// <summary>Completing while the provider is still ahead of the index would commit bytes Core never
    /// hashed. The skip has to be spent by the part that re-sends them first.</summary>
    [Fact]
    public async Task CompleteAsync_refuses_to_finish_while_a_skip_is_outstanding()
    {
        var handler = Script().AcceptFragments(0, Aligned, Big);
        var (adapter, session) = await ResumedAsync(handler, probeCommitted: Aligned + Alignment, total: Big);
        await using var owner = adapter;
        await using var resumed = session;

        await resumed.RewindAsync(PartSize, 2, Ct);

        var act = async () => await resumed.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("ahead of");
    }

    // ---- abort --------------------------------------------------------------

    [Fact]
    public async Task AbortAsync_deletes_the_upload_url_once()
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Delete), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        await session.AbortAsync(Ct);
        await session.AbortAsync(Ct);

        var deletes = handler.RequestsMatching(WasUpload(HttpMethod.Delete));
        deletes.Should().ContainSingle();
        deletes[0].Header("Authorization").Should().BeNull();
    }

    /// <summary>Graph keeps no partial object for a cancelled session, so an upload URL it will not drop
    /// leaks nothing but itself and expires on its own. An abort that cannot reach the provider must not
    /// fail the caller's teardown.</summary>
    [Fact]
    public async Task AbortAsync_ignores_a_refusal()
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Delete), _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);

        var act = async () => await session.AbortAsync(Ct);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task An_aborted_session_can_no_longer_be_used()
    {
        var handler = Script();
        handler.Always(IsUpload(HttpMethod.Delete), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = Adapter(handler);
        var session = await adapter.BeginUploadAsync(TargetPath, PartSize, new PutOptions(), Ct);
        await session.AbortAsync(Ct);

        var write = async () => await session.WritePartAsync(1, new MemoryStream(new byte[8]), 8, Ct);
        var serialize = session.Serialize;

        await write.Should().ThrowAsync<StorageException>();
        serialize.Should().Throw<StorageException>();
    }

    /// <summary>One part of <see cref="Aligned"/> bytes whose second fragment finishes the object.</summary>
    private static ScriptedHandler AdoptedScript()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(FragmentSize, Aligned));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01ADOPTED", "big.bin", size: Aligned, quickXor: QuickXor),
                HttpStatusCode.Created));

        return handler;
    }
}

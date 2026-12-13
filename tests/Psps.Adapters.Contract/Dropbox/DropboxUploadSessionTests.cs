using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.Dropbox.DropboxSession;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>The Dropbox upload session (DS §6.2, §7.5): <c>upload_session/start</c>, sequential
/// <c>append_v2</c>s of at most <c>AppendMax</c>, a zero-byte append as the rewind probe, and
/// <c>finish</c>. Limits are shrunk (150 KiB for 150 MiB) so the shapes stay the brief's.</summary>
public sealed class DropboxUploadSessionTests
{
    // ---- begin ---------------------------------------------------------------

    /// <summary>No declared size is needed: an upload session takes appends at whatever offsets arrive, so a
    /// partition needs no <c>RequiresUploadLength</c> and S3 multipart uploads can land here.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(123_456L)]
    public async Task BeginUploadAsync_starts_a_session_with_an_empty_body_whether_or_not_a_total_is_declared(long? total)
    {
        var handler = Script();
        await using var adapter = Adapter(handler);

        await using var session = await adapter.BeginUploadAsync(TargetPath, total, new PutOptions(), Ct);

        var start = handler.RequestsMatching(WasSession("start")).Should().ContainSingle().Which;
        start.BodyLength.Should().Be(0);
        start.Arg().GetProperty("close").GetBoolean().Should().BeFalse();
        start.Header("Authorization").Should().Be("Bearer " + DropboxTestClient.AccessToken);

        State(session).GetProperty("sessionId").GetString().Should().Be(SessionId);
        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
        session.SupportsUnorderedParts.Should().BeFalse();
    }

    [Fact]
    public async Task BeginUploadAsync_of_the_partition_root_is_refused_before_any_request()
    {
        var handler = new ScriptedHandler().WithToken();
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.BeginUploadAsync(Psps.Core.Paths.ProviderPath.Root, null, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageException>();
        handler.ApiRequests().Should().BeEmpty();
    }

    [Fact]
    public async Task A_start_that_names_no_session_is_a_storage_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(IsSession("start"), _ => Scripted.Json("{}"));
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageException>();
    }

    // ---- write ---------------------------------------------------------------

    /// <summary>200 "MiB" is two appends — 150 then 50 — at the right offsets, each byte-for-byte the
    /// caller's, and the stream is read to its end.</summary>
    [Fact]
    public async Task WritePartAsync_issues_appends_of_at_most_AppendMax_at_the_right_offsets()
    {
        var payload = TestBytes(200 * Kib, seed: 1);
        var handler = Script().AcceptAppends(2);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var content = new EofStream(payload);
        var result = await session.WritePartAsync(1, content, payload.Length, Ct);

        result.Should().Be(new PartResult(1, payload.Length, null));
        content.SawEof.Should().BeTrue();

        var appends = handler.Appends();
        appends.Should().HaveCount(2);
        appends[0].CursorOffset().Should().Be(0);
        appends[0].Body.Should().Equal(payload[..AppendMax]);
        appends[1].CursorOffset().Should().Be(AppendMax);
        appends[1].Body.Should().Equal(payload[AppendMax..]);
        foreach (var append in appends)
        {
            append.Arg().GetProperty("cursor").GetProperty("session_id").GetString().Should().Be(SessionId);
            append.Arg().GetProperty("close").GetBoolean().Should().BeFalse();
            append.ContentType.Should().Be("application/octet-stream");
        }

        session.BytesAccepted.Should().Be(payload.Length);
        session.NextPartNumber.Should().Be(2);
        State(session).GetProperty("offset").GetInt64().Should().Be(payload.Length);
    }

    [Fact]
    public async Task A_second_part_continues_at_the_offset_the_first_left()
    {
        var first = TestBytes(40 * Kib, seed: 2);
        var second = TestBytes(30 * Kib, seed: 3);
        var handler = Script().AcceptAppends(2);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        await session.WritePartAsync(1, new MemoryStream(first), first.Length, Ct);
        await session.WritePartAsync(2, new MemoryStream(second), second.Length, Ct);

        handler.Appends()[1].CursorOffset().Should().Be(first.Length);
        session.BytesAccepted.Should().Be(first.Length + second.Length);
    }

    [Fact]
    public async Task WritePartAsync_refuses_a_part_out_of_order()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(2, new MemoryStream(new byte[10]), 10, Ct);

        await act.Should().ThrowAsync<StorageException>();
        handler.Appends().Should().BeEmpty();
    }

    [Fact]
    public async Task A_part_whose_stream_ends_early_throws_and_leaves_the_session_at_the_same_boundary()
    {
        var handler = Script();
        handler.Always(IsSession("append_v2"), _ => Scripted.Json("null"));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10 * Kib]), 20 * Kib, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
        session.BytesAccepted.Should().Be(0);
        session.NextPartNumber.Should().Be(1);
    }

    [Fact]
    public async Task A_part_longer_than_declared_is_refused()
    {
        var handler = Script().AcceptAppends(1);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[11]), 10, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("longer than the declared length");
        session.NextPartNumber.Should().Be(1);
    }

    [Fact]
    public async Task A_part_that_would_pass_the_declared_total_is_refused_before_any_request()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 10, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[11]), 11, Ct);

        await act.Should().ThrowAsync<StorageException>();
        handler.Appends().Should().BeEmpty();
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("closed")]
    public async Task A_session_that_is_gone_on_an_append_is_lost(string summary)
    {
        var handler = Script();
        handler.On(IsSession("append_v2"), _ => DropboxTestClient.Conflict(summary));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10]), 10, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    /// <summary>On a DATA append an <c>incorrect_offset</c> is not guessed at: the part fails, and Core's
    /// next resume rewinds to the boundary the index recorded.</summary>
    [Fact]
    public async Task An_incorrect_offset_on_a_data_append_fails_the_part_without_guessing()
    {
        var handler = Script();
        handler.On(IsSession("append_v2"), _ => IncorrectOffset(5));
        await using var adapter = Adapter(handler, resilience: Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10]), 10, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Should().NotBeOfType<StorageSessionLostException>();
        handler.Appends().Should().ContainSingle();
        session.BytesAccepted.Should().Be(0);
    }

    /// <summary>An append carries the caller's forward-only stream, so it is sent exactly once.</summary>
    [Fact]
    public async Task A_5xx_on_an_append_is_not_retried()
    {
        var handler = Script();
        handler.Always(IsSession("append_v2"), _ => DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable"));
        await using var adapter = Adapter(handler, resilience: Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10]), 10, Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.Appends().Should().ContainSingle();
    }

    /// <summary>An append's body is the caller's, so the attempt timeout does not cover it: a slow line
    /// takes as long as it needs. On a fake clock: the body's first read moves it past twice the attempt
    /// timeout.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_slow_append_body_is_not_cut_off()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var attempt = TimeSpan.FromMinutes(1);
        var payload = TestBytes(10 * Kib, seed: 4);
        var handler = Script().AcceptAppends(1);
        await using var adapter = Adapter(
            handler, resilience: DropboxTestClient.NoResilience with { AttemptTimeout = attempt }, clientTimeProvider: time);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), ct);

        await session.WritePartAsync(1, new SlowStream(payload, time, attempt * 2, firstReadOnly: true), payload.Length, ct);

        handler.Appends().Single().Body.Should().Equal(payload);
    }

    /// <summary>End to end through the real <see cref="HttpClient"/>: an append refused with a 10 MiB body
    /// (a misbehaving proxy, say) is read only up to the error cap — asserted on the bytes the scripted
    /// stream actually handed out — and the <c>error_summary</c> tag, which closes well inside the cap, still
    /// decides what the failure maps to.</summary>
    [Fact]
    public async Task An_append_error_with_a_10_MiB_body_reads_at_most_the_cap()
    {
        const int Cap = DropboxResilienceOptions.DefaultMaxErrorBodyBytes;
        var json = "{\"error_summary\":\"too_many_write_operations/..\",\"error\":{}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = Script();
        handler.On(IsSession("append_v2"), _ => new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StreamContent(counting) });

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);

        var act = async () => await session.WritePartAsync(1, new MemoryStream(new byte[10]), 10, Ct);

        await act.Should().ThrowAsync<StorageRateLimitedException>("the tag, not just the 409, decided this");
        counting.BytesRead.Should().BeLessThanOrEqualTo(
            Cap + 128 * 1024,
            "at most the cap, plus at most one read-buffer's worth the reader had already asked for");
    }

    // ---- rewind --------------------------------------------------------------

    /// <summary>The ordinary resume: a zero-byte append at the recorded offset succeeds, so Dropbox holds
    /// exactly what the index recorded.</summary>
    [Fact]
    public async Task A_rewind_whose_probe_succeeds_is_a_no_op()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, payload) = await WriteOnePartAsync(adapter, handler);
        handler.AcceptAppends(1);

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        await session.RewindAsync(payload.Length, 2, Ct);

        var probe = handler.Appends()[^1];
        probe.BodyLength.Should().Be(0);
        probe.CursorOffset().Should().Be(payload.Length);
        session.BytesAccepted.Should().Be(payload.Length);
        session.NextPartNumber.Should().Be(2);
    }

    /// <summary>ADR-0017's crash window: an append reached Dropbox but its index commit was lost, so
    /// Dropbox is AHEAD. The session skips forward; the re-sent part's first bytes are read (Core hashes
    /// them) and not forwarded again.</summary>
    [Fact]
    public async Task A_rewind_that_finds_the_provider_ahead_skips_the_bytes_it_already_holds()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        const int Ahead = 7 * Kib;
        handler.On(IsSession("append_v2"), _ => IncorrectOffset(first.Length + Ahead));
        handler.AcceptAppends(1);

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        await session.RewindAsync(first.Length, 2, Ct);

        session.BytesAccepted.Should().Be(first.Length, "the index's position is unchanged");
        State(session).GetProperty("skip").GetInt64().Should().Be(Ahead);

        var second = TestBytes(20 * Kib, seed: 5);
        var content = new EofStream(second);
        await session.WritePartAsync(2, content, second.Length, Ct);

        var append = handler.Appends()[^1];
        append.CursorOffset().Should().Be(first.Length + Ahead);
        append.Body.Should().Equal(second[Ahead..]);
        content.SawEof.Should().BeTrue();
        session.BytesAccepted.Should().Be(first.Length + second.Length);
        State(session).GetProperty("skip").GetInt64().Should().Be(0);
    }

    [Fact]
    public async Task A_rewind_repeated_at_the_same_boundary_adds_no_skip()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        handler.On(IsSession("append_v2"), _ => IncorrectOffset(first.Length + 100));
        handler.AcceptAppends(1);

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        await session.RewindAsync(first.Length, 2, Ct);
        await session.RewindAsync(first.Length, 2, Ct);

        State(session).GetProperty("skip").GetInt64().Should().Be(100);
    }

    [Fact]
    public async Task A_rewind_that_finds_the_provider_behind_fails_closed()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        handler.On(IsSession("append_v2"), _ => IncorrectOffset(first.Length - 1));

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        var act = async () => await session.RewindAsync(first.Length, 2, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Should().NotBeOfType<StorageSessionLostException>();
        thrown.Message.Should().Contain("fewer bytes");
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("closed")]
    public async Task A_rewind_on_a_session_that_is_gone_is_lost(string summary)
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        handler.On(IsSession("append_v2"), _ => DropboxTestClient.Conflict(summary));

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        var act = async () => await session.RewindAsync(first.Length, 2, Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    [Fact]
    public async Task A_rewind_to_a_boundary_other_than_the_serialised_one_is_refused_without_a_request()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        var before = handler.Appends().Count;

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        var act = async () => await session.RewindAsync(first.Length - 1, 2, Ct);

        await act.Should().ThrowAsync<StorageException>().WithMessage("*unreachable boundary*");
        handler.Appends().Should().HaveCount(before);
    }

    /// <summary>An <c>incorrect_offset</c> that does not say where Dropbox stands tells the rewind nothing
    /// it can act on.</summary>
    [Fact]
    public async Task A_rewind_probe_refused_without_a_correct_offset_fails()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        handler.On(IsSession("append_v2"), _ => DropboxTestClient.Conflict("incorrect_offset"));

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        var act = async () => await session.RewindAsync(first.Length, 2, Ct);

        await act.Should().ThrowAsync<StorageException>();
    }

    // ---- complete ------------------------------------------------------------

    [Fact]
    public async Task CompleteAsync_finishes_with_the_commit_and_reports_the_file()
    {
        var payload = TestBytes(40 * Kib, seed: 6);
        var mtime = new DateTimeOffset(2026, 5, 6, 7, 8, 9, 500, TimeSpan.Zero);
        var handler = Script().AcceptAppends(1).WithFinish(payload.Length, HashOf(payload));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, payload.Length, new PutOptions(Mtime: mtime), Ct);

        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);
        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:FINISHED"));
        result.Size.Should().Be(payload.Length);
        result.ProviderHash.Should().Be(HashOf(payload));
        result.ProviderHashKind.Should().Be("dropbox");

        var finish = handler.RequestsMatching(WasSession("finish")).Should().ContainSingle().Which;
        finish.BodyLength.Should().Be(0);
        finish.CursorOffset().Should().Be(payload.Length);
        finish.Arg().GetProperty("cursor").GetProperty("session_id").GetString().Should().Be(SessionId);
        var commit = finish.Arg().GetProperty("commit");
        commit.GetProperty("path").GetString().Should().Be(TargetApiPath);
        commit.GetProperty("mode").GetString().Should().Be("overwrite");
        commit.GetProperty("autorename").GetBoolean().Should().BeFalse();
        commit.GetProperty("mute").GetBoolean().Should().BeTrue();
        commit.GetProperty("client_modified").GetString().Should().Be("2026-05-06T07:08:09Z");

        var serialize = () => session.Serialize();
        serialize.Should().Throw<StorageException>("a finished session has no provider state left to persist");
    }

    [Fact]
    public async Task CompleteAsync_refuses_a_size_that_disagrees_with_what_went_up()
    {
        var payload = TestBytes(10 * Kib, seed: 7);
        var handler = Script().AcceptAppends(1).WithFinish(payload.Length + 1, HashOf(payload));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("size");
    }

    [Fact]
    public async Task CompleteAsync_refuses_an_answer_without_a_content_hash()
    {
        var payload = TestBytes(10 * Kib, seed: 8);
        var handler = Script().AcceptAppends(1).WithFinish(payload.Length, contentHash: null);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("no content hash");
    }

    [Fact]
    public async Task A_zero_byte_upload_finishes_with_no_append_at_all()
    {
        var empty = HashOf([]);
        var handler = Script().WithFinish(0, empty);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        result.Size.Should().Be(0);
        result.ProviderHash.Should().Be(empty);
        handler.Appends().Should().BeEmpty();
        handler.RequestsMatching(WasSession("finish")).Single().CursorOffset().Should().Be(0);
    }

    [Fact]
    public async Task CompleteAsync_refuses_an_upload_short_of_its_declared_total_without_a_request()
    {
        var handler = Script().AcceptAppends(1);
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 20, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(new byte[10]), 10, Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        await act.Should().ThrowAsync<StorageException>();
        handler.RequestsMatching(WasSession("finish")).Should().BeEmpty();
    }

    /// <summary>Bytes the provider took but the hash never saw cannot be committed.</summary>
    [Fact]
    public async Task CompleteAsync_refuses_while_bytes_are_still_to_be_skipped()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, first) = await WriteOnePartAsync(adapter, handler);
        handler.On(IsSession("append_v2"), _ => IncorrectOffset(first.Length + 10));

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        await session.RewindAsync(first.Length, 2, Ct);
        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("ahead");
        handler.RequestsMatching(WasSession("finish")).Should().BeEmpty();
    }

    [Fact]
    public async Task A_finish_on_a_session_that_is_gone_is_lost()
    {
        var handler = Script();
        handler.On(IsSession("finish"), _ => DropboxTestClient.Conflict("lookup_failed/not_found"));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
    }

    [Fact]
    public async Task A_finish_refused_at_the_offset_is_a_plain_failure()
    {
        var handler = Script();
        handler.On(IsSession("finish"), _ => DropboxTestClient.DropboxError(
            HttpStatusCode.Conflict,
            "lookup_failed/incorrect_offset",
            "{\".tag\":\"lookup_failed\",\"lookup_failed\":{\".tag\":\"incorrect_offset\",\"correct_offset\":3}}"));
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Should().NotBeOfType<StorageSessionLostException>();
        DropboxErrors.CorrectOffsetOf(thrown).Should().Be(3, "the nested correct_offset is read where the body is mapped");
    }

    /// <summary>The retry trap on finish: the first finish succeeded but its answer was lost, the pipeline
    /// retried, and Dropbox says the session is closed. The object IS there; the session adopts it from the
    /// commit path instead of reporting a lost session over a good upload.</summary>
    [Fact]
    public async Task A_finish_whose_answer_was_lost_adopts_the_committed_file()
    {
        var payload = TestBytes(10 * Kib, seed: 9);
        var handler = Script().AcceptAppends(1);
        handler.Throw(IsSession("finish"), () => new HttpRequestException("connection reset"));
        handler.On(IsSession("finish"), _ => DropboxTestClient.Conflict("lookup_failed/closed"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", TargetApiPath),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:ADOPTED", "big.bin", payload.Length, TargetApiPath, contentHash: HashOf(payload))));
        await using var adapter = Adapter(handler, resilience: Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, Ct);

        var result = await session.CompleteAsync(new CompleteOptions(), Ct);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:ADOPTED"));
        result.Size.Should().Be(payload.Length);
        handler.RequestsMatching(WasSession("finish")).Should().HaveCount(2);
    }

    /// <summary>The live shape of the trap (review I1): the first finish is still assembling a large object
    /// when its attempt timeout fires, the retry meets a closed session, and the committed file is not visible
    /// the first time it is looked up. The lookup is polled a bounded number of times, and the upload is
    /// adopted rather than reported lost.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_finish_that_outlives_its_attempt_is_adopted_once_the_file_becomes_visible()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var payload = TestBytes(10 * Kib, seed: 15);
        var handler = Script().AcceptAppends(1);
        handler.Hang(IsSession("finish"), out var hung);
        handler.On(IsSession("finish"), _ => DropboxTestClient.Conflict("lookup_failed/closed"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata", "path", TargetApiPath), _ => DropboxTestClient.Conflict("path/not_found"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", TargetApiPath),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:LATE", "big.bin", payload.Length, TargetApiPath, contentHash: HashOf(payload))));

        var quick = Retrying with
        {
            AttemptTimeout = TimeSpan.FromMinutes(1),
            CompleteAttemptTimeout = TimeSpan.FromMinutes(1),
        };
        await using var adapter = DropboxTestClient.Adapter(
            handler, resilience: quick, limits: Limits, timeProvider: new RecordingTimeProvider(), clientTimeProvider: time);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), ct);
        await session.WritePartAsync(1, new MemoryStream(payload), payload.Length, ct);

        var pending = session.CompleteAsync(new CompleteOptions(), ct);
        await hung;
        time.Advance(quick.EffectiveCompleteAttemptTimeout);

        var result = await pending;

        result.Ref.Should().Be(DropboxRefs.ToRef("id:LATE"));
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().HaveCount(2);
    }

    [Fact]
    public async Task A_lost_finish_whose_file_never_appears_is_lost_after_a_bounded_number_of_lookups()
    {
        var handler = Script();
        handler.Throw(IsSession("finish"), () => new HttpRequestException("connection reset"));
        handler.On(IsSession("finish"), _ => DropboxTestClient.Conflict("lookup_failed/closed"));
        handler.Always(DropboxTestClient.IsRpc("files/get_metadata"), _ => DropboxTestClient.Conflict("path/not_found"));
        await using var adapter = DropboxTestClient.Adapter(handler, resilience: Retrying, limits: Limits, timeProvider: new RecordingTimeProvider());
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().HaveCount(Limits.FinishLookupAttempts);
    }

    /// <summary>Finish has its own, longer bound: a Dropbox still assembling the object past the ordinary
    /// attempt timeout is waited for, not cut off. On a fake clock: the answer comes twice the attempt
    /// timeout after the request landed, well inside the completion bound.</summary>
    [Fact(Timeout = 20_000)]
    public async Task A_slow_finish_is_not_cut_off_at_the_ordinary_attempt_timeout()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider();
        var bounded = DropboxTestClient.NoResilience with
        {
            AttemptTimeout = TimeSpan.FromMinutes(1),
            CompleteAttemptTimeout = TimeSpan.FromMinutes(10),
        };

        var handler = Script();
        handler.OnAfter(
            IsSession("finish"),
            time,
            bounded.EffectiveAttemptTimeout * 2,
            _ => Scripted.Json(DropboxTestClient.FileJson("id:SLOW", "big.bin", 0, TargetApiPath, contentHash: HashOf([]))));

        await using var adapter = Adapter(handler, resilience: bounded, clientTimeProvider: time);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), ct);

        var result = await session.CompleteAsync(new CompleteOptions(), ct);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:SLOW"));
        handler.RequestsMatching(WasSession("finish")).Should().ContainSingle();
    }

    /// <summary>The same "closed" on the FIRST attempt is not a lost answer — nothing of ours was committed
    /// by this call — so it is not adopted.</summary>
    [Fact]
    public async Task A_finish_closed_on_its_first_attempt_is_not_adopted()
    {
        var handler = Script();
        handler.On(IsSession("finish"), _ => DropboxTestClient.Conflict("lookup_failed/closed"));
        await using var adapter = Adapter(handler, resilience: Retrying);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);

        var act = async () => await session.CompleteAsync(new CompleteOptions(), Ct);

        await act.Should().ThrowAsync<StorageSessionLostException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().BeEmpty();
    }

    // ---- abort ---------------------------------------------------------------

    /// <summary>Dropbox has no cancel endpoint (an idle session expires after 48 hours): abort sends
    /// nothing, and the session is finished.</summary>
    [Fact]
    public async Task AbortAsync_sends_nothing_and_finishes_the_session()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, null, new PutOptions(), Ct);
        var before = handler.Requests.Count;

        await session.AbortAsync(Ct);
        await session.AbortAsync(Ct);

        handler.Requests.Should().HaveCount(before);
        var write = async () => await session.WritePartAsync(1, new MemoryStream(new byte[1]), 1, Ct);
        await write.Should().ThrowAsync<StorageException>();
    }

    /// <summary>Records whether a read ever came back empty — the contract's end-of-stream signal.</summary>
    private sealed class EofStream(byte[] data) : MemoryStream(data)
    {
        public bool SawEof { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Track(base.Read(buffer, offset, count), count);

        public override int Read(Span<byte> buffer) => Track(base.Read(buffer), buffer.Length);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Track(await base.ReadAsync(buffer, cancellationToken), buffer.Length);

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Track(await base.ReadAsync(buffer.AsMemory(offset, count), cancellationToken), count);

        private int Track(int read, int requested)
        {
            if (read == 0 && requested > 0)
            {
                SawEof = true;
            }

            return read;
        }
    }
}

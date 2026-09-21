using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.GoogleDrive.DriveSession;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>What <c>uploads.provider_session_json</c> has to carry for a Drive session to survive a restart
/// (DS §6.2): the session URI, how much Drive has committed, and the sub-alignment tail that was read from
/// the caller but could not be sent yet. Lose the tail and the object is missing those bytes; lose the
/// committed count and the next chunk lands at the wrong offset.
///
/// <para>A tampered or truncated state is corruption, not something to guess at:
/// <see cref="IStorageAdapter.ResumeUploadAsync"/> throws the base <see cref="StorageException"/> and Core
/// answers 409 <c>UploadCorrupted</c>.</para></summary>
public sealed class GoogleDriveSessionStateTests
{
    [Fact]
    public async Task Serialized_state_round_trips_through_ResumeUploadAsync()
    {
        var handler = Script().AcceptChunks(Aligned);
        await using var adapter = Adapter(handler);

        var (state, payload) = await WriteOnePartAsync(adapter, total: PartSize);

        var json = JsonDocument.Parse(state).RootElement;
        json.GetProperty("v").GetInt32().Should().Be(1);
        json.GetProperty("uri").GetString().Should().Be(SessionUri);
        json.GetProperty("path").GetString().Should().Be("big.bin");
        json.GetProperty("sent").GetInt64().Should().Be(Aligned);
        json.GetProperty("total").GetInt64().Should().Be(PartSize);
        json.GetProperty("contentType").GetString().Should().Be("text/plain");
        json.GetProperty("nextPart").GetInt32().Should().Be(2);
        json.GetProperty("skip").GetInt64().Should().Be(0);
        Convert.FromBase64String(json.GetProperty("tail").GetString()!).Should().Equal(payload[Aligned..]);

        var before = handler.Requests.Count;
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);

        resumed.BytesAccepted.Should().Be(PartSize);
        resumed.NextPartNumber.Should().Be(2);
        resumed.Serialize().Should().Be(state, "URI, committed count, tail, next part and the metadata all survive");
        handler.Requests.Count.Should().Be(before, "rehydrating costs nothing; the rewind that follows is what asks Drive");
    }

    /// <summary>The point of carrying the tail: a session that comes back from the index finishes the object
    /// with the bytes it read before the restart, which Drive never saw.</summary>
    [Fact]
    public async Task A_resumed_session_completes_with_the_tail_it_carried()
    {
        var handler = Script().AcceptChunks(Aligned);
        await using var adapter = Adapter(handler);

        var (state, payload) = await WriteOnePartAsync(adapter);

        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-big", "big.bin", size: PartSize)));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        var final = handler.RequestsMatching(GoogleDriveTestClient.WasSession(HttpMethod.Put, SessionUri)).Last();
        final.Body.Should().Equal(payload[Aligned..]);
        final.ContentRange.Should().Be($"bytes {Aligned}-{PartSize - 1}/{PartSize}");
        result.Size.Should().Be(PartSize);
    }

    [Theory]
    [InlineData("\"v\":1", "\"v\":2", "a state from a future version")]
    [InlineData("\"nextPart\":2", "\"nextPart\":0", "a part number below one")]
    [InlineData("\"sent\":5242880", "\"sent\":-1", "a negative committed count")]
    [InlineData("\"skip\":0", "\"skip\":99999999", "a skip wider than what Drive holds")]
    [InlineData("\"tail\":\"", "\"tail\":\"not base64!!", "a tail that is not base64")]
    [InlineData("\"uri\":\"https://upload.example.test/resumable/session-1\"", "\"uri\":\"\"", "a state with no session URI")]
    public async Task Resume_refuses_a_tampered_state(string find, string replace, string why)
    {
        var handler = Script().AcceptChunks(Aligned);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        var tampered = state.Replace(find, replace, StringComparison.Ordinal);
        tampered.Should().NotBe(state, "the theory has to actually change the state");

        var act = async () => await adapter.ResumeUploadAsync(tampered, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>(why)).Which;
        thrown.GetType().Should().Be(typeof(StorageException), "corruption is neither a not-found nor an outage");
    }

    [Fact]
    public async Task Resume_refuses_a_state_that_is_not_json()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.ResumeUploadAsync("not json at all", Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType().Should().Be(typeof(StorageException));
    }

    /// <summary>A serialised state points at live provider state, so it only exists while the session does:
    /// handing Core a state for a finished session would give it a row it could later "resume" into a
    /// session URI Drive has already dropped.</summary>
    [Fact]
    public async Task A_completed_session_has_no_state_to_serialise()
    {
        var handler = Script();
        handler.On(
            GoogleDriveTestClient.IsSession(HttpMethod.Put, SessionUri),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-empty", "big.bin", size: 0)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);
        await session.CompleteAsync(new CompleteOptions(), Ct);

        var serialize = session.Serialize;

        serialize.Should().Throw<StorageException>();
    }
}

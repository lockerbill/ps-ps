using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.OneDrive.OneDriveSession;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>What <c>uploads.provider_session_json</c> has to carry for a OneDrive session to survive a
/// restart (DS §6.2): the upload URL, how much Graph has taken, the sub-320 KiB tail that was read from the
/// caller but could not be sent yet, and — unlike Drive — the driveItem a fragment may already have handed
/// back, because the URL that produced it is spent and no later request can ask for it again.
///
/// <para>A tampered or truncated state is corruption, not something to guess at:
/// <see cref="IStorageAdapter.ResumeUploadAsync"/> throws the base <see cref="StorageException"/> and Core
/// answers 409 <c>UploadCorrupted</c>.</para></summary>
public sealed class OneDriveSessionStateTests
{
    [Fact]
    public async Task Serialized_state_round_trips_through_ResumeUploadAsync()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        await using var adapter = Adapter(handler);

        var (state, payload) = await WriteOnePartAsync(adapter);

        var json = JsonDocument.Parse(state).RootElement;
        json.GetProperty("v").GetInt32().Should().Be(1);
        json.GetProperty("url").GetString().Should().Be(UploadUrl);
        json.GetProperty("path").GetString().Should().Be("big.bin");
        json.GetProperty("sent").GetInt64().Should().Be(Aligned);
        json.GetProperty("total").GetInt64().Should().Be(PartSize);
        json.GetProperty("contentType").GetString().Should().Be("text/plain");
        json.GetProperty("nextPart").GetInt32().Should().Be(2);
        json.GetProperty("skip").GetInt64().Should().Be(0);
        json.GetProperty("item").ValueKind.Should().Be(JsonValueKind.Null, "nothing has finished the object yet");
        Convert.FromBase64String(json.GetProperty("tail").GetString()!).Should().Equal(payload[Aligned..]);

        var before = handler.Requests.Count;
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);

        resumed.BytesAccepted.Should().Be(PartSize);
        resumed.NextPartNumber.Should().Be(2);
        resumed.Serialize().Should().Be(state, "URL, committed count, tail, next part and the metadata all survive");
        handler.Requests.Count.Should().Be(before, "rehydrating costs nothing; the rewind that follows is what asks Graph");
    }

    /// <summary>The point of carrying the tail: a session that comes back from the index finishes the object
    /// with the bytes it read before the restart, which Graph never saw.</summary>
    [Fact]
    public async Task A_resumed_session_completes_with_the_tail_it_carried()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        await using var adapter = Adapter(handler);

        var (state, payload) = await WriteOnePartAsync(adapter);

        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("01DONE", "big.bin", size: PartSize)));

        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        var final = handler.UploadPuts().Last();
        final.Body.Should().Equal(payload[Aligned..]);
        final.ContentRange.Should().Be($"bytes {Aligned}-{PartSize - 1}/{PartSize}");
        result.Size.Should().Be(PartSize);
    }

    /// <summary>The adopted driveItem is the one thing in this state that CANNOT be re-derived: Drive's
    /// probe answers a finished upload with the resource, but a spent Graph upload URL answers 404. So it
    /// travels in the state, and a session rehydrated from it completes without a request.</summary>
    [Fact]
    public async Task An_adopted_driveItem_survives_the_round_trip()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Accepted(FragmentSize, Aligned));
        handler.On(
            IsUpload(HttpMethod.Put),
            _ => Scripted.Json(
                OneDriveTestClient.ItemJson("01ADOPTED", "big.bin", size: Aligned, quickXor: "cXVpY2t4b3JoYXNoISE="),
                HttpStatusCode.Created));

        await using var adapter = Adapter(handler);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, Aligned, new PutOptions(), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(TestBytes(Aligned, seed: 61)), Aligned, Ct);
            state = live.Serialize();
        }

        JsonDocument.Parse(state).RootElement.GetProperty("item").GetProperty("id").GetString().Should().Be("01ADOPTED");

        var before = handler.Requests.Count;
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        var result = await resumed.CompleteAsync(new CompleteOptions(), Ct);

        handler.Requests.Count.Should().Be(before, "the object is already there");
        result.Size.Should().Be(Aligned);
        result.ProviderHash.Should().Be("cXVpY2t4b3JoYXNoISE=");
    }

    [Theory]
    [InlineData("\"v\":1", "\"v\":2", "a state from a future version")]
    [InlineData("\"nextPart\":2", "\"nextPart\":0", "a part number below one")]
    [InlineData("\"sent\":5242880", "\"sent\":-1", "a negative committed count")]
    [InlineData("\"skip\":0", "\"skip\":99999999", "a skip wider than what Graph holds")]
    [InlineData("\"tail\":\"", "\"tail\":\"not base64!!", "a tail that is not base64")]
    [InlineData("\"url\":\"https://upload.example.test/graph/session-1\"", "\"url\":\"\"", "a state with no upload URL")]
    [InlineData("\"url\":\"https://upload.example.test/graph/session-1\"", "\"url\":\"http://upload.example.test/graph/session-1\"", "an upload URL downgraded to plaintext")]
    [InlineData("\"url\":\"https://upload.example.test/graph/session-1\"", "\"url\":\"/graph/session-1\"", "an upload URL that is not absolute")]
    [InlineData("\"total\":5342880", "\"total\":1024", "a total below what the provider already holds")]
    public async Task Resume_refuses_a_tampered_state(string find, string replace, string why)
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        var tampered = state.Replace(find, replace, StringComparison.Ordinal);
        tampered.Should().NotBe(state, "the theory has to actually change the state");

        var act = async () => await adapter.ResumeUploadAsync(tampered, Ct);

        var thrown = (await act.Should().ThrowAsync<StorageException>(why)).Which;
        thrown.GetType().Should().Be(typeof(StorageException), "corruption is neither a not-found nor an outage");
    }

    /// <summary>A tail is by construction shorter than one fragment alignment unit — it is the remainder
    /// that could not be sent. One that claims 320 KiB or more describes a session this code could never
    /// have written, and following it would put the next fragment at the wrong offset.</summary>
    [Fact]
    public async Task Resume_refuses_a_tail_that_reaches_the_alignment()
    {
        var tampered = await TamperedStateAsync(node => node["tail"] = Convert.ToBase64String(new byte[Alignment]));

        await RefusesAsync(tampered);
    }

    /// <summary>The tail is bytes the provider does NOT hold yet, so together with what it does hold it can
    /// never exceed the total the upload declared. A state that says otherwise would have the completing PUT
    /// quote a range running off the end of the object.</summary>
    [Fact]
    public async Task Resume_refuses_a_tail_that_runs_past_the_declared_total()
    {
        var tampered = await TamperedStateAsync(node => node["total"] = Aligned + 1);

        await RefusesAsync(tampered);
    }

    /// <summary>A committed count off the 320 KiB grid is NOT refused, and that is deliberate. Graph does
    /// not promise that <c>nextExpectedRanges</c> lands on a fragment boundary — an interrupted fragment can
    /// leave it anywhere — and <see cref="IUploadSession.RewindAsync"/> writes exactly that value into the
    /// state. Refusing it would reject a state the provider itself produced and throw away a resumable
    /// multi-gigabyte upload.</summary>
    [Fact]
    public async Task Resume_accepts_a_committed_count_off_the_fragment_grid()
    {
        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        var node = JsonNode.Parse(state)!;
        node["sent"] = Aligned + 1;
        node["total"] = 20 * 1024 * 1024;

        await using var resumed = await adapter.ResumeUploadAsync(node.ToJsonString(), Ct);

        resumed.BytesAccepted.Should().Be(Aligned + 1 + Tail);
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
    /// handing Core a state for a finished session would give it a row it could later "resume" into an
    /// upload URL Graph has already dropped.</summary>
    [Fact]
    public async Task A_completed_session_has_no_state_to_serialise()
    {
        var handler = Script();
        handler.On(IsUpload(HttpMethod.Put), _ => Scripted.Json(OneDriveTestClient.ItemJson("01EMPTY", "big.bin", size: 0)));

        await using var adapter = Adapter(handler);
        await using var session = await adapter.BeginUploadAsync(TargetPath, 0, new PutOptions(), Ct);
        await session.CompleteAsync(new CompleteOptions(), Ct);

        var serialize = session.Serialize;

        serialize.Should().Throw<StorageException>();
    }

    /// <summary>A state a real part write produced, then edited as a document. The tampering theory above
    /// works by string replacement, which cannot reach a base64 field: <see cref="JsonSerializer"/> escapes
    /// <c>+</c> and <c>/</c>, so the text in the state is not the text the test would search for.</summary>
    private static async Task<string> TamperedStateAsync(Action<JsonNode> edit)
    {
        ArgumentNullException.ThrowIfNull(edit);

        var handler = Script().AcceptFragments(0, Aligned, PartSize);
        await using var adapter = Adapter(handler);

        var (state, _) = await WriteOnePartAsync(adapter);
        var node = JsonNode.Parse(state)!;
        edit(node);

        return node.ToJsonString();
    }

    private static async Task RefusesAsync(string state)
    {
        await using var adapter = Adapter(Script());

        var act = async () => await adapter.ResumeUploadAsync(state, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.GetType()
            .Should().Be(typeof(StorageException), "corruption is neither a not-found nor an outage");
    }
}

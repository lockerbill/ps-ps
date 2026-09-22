using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.Dropbox.DropboxSession;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary><c>uploads.provider_session_json</c> for a Dropbox session:
/// <c>{"v":1,"sessionId","path","offset","total","mtime","nextPart","skip"}</c>. A resume reads it back
/// strictly — it is a database row, and a tampered one must never commit an object somewhere the partition
/// does not own, or claim a position the session never reached.</summary>
public sealed class DropboxSessionStateTests
{
    [Fact]
    public async Task Serialize_and_resume_round_trip_without_a_request()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var mtime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        handler.AcceptAppends(1);

        string state;
        await using (var live = await adapter.BeginUploadAsync(TargetPath, 500 * Kib, new PutOptions(Mtime: mtime), Ct))
        {
            await live.WritePartAsync(1, new MemoryStream(TestBytes(40 * Kib, 1)), 40 * Kib, Ct);
            state = live.Serialize();
        }

        var json = JsonNode.Parse(state)!.AsObject();
        json["v"]!.GetValue<int>().Should().Be(1);
        json["sessionId"]!.GetValue<string>().Should().Be(SessionId);
        json["path"]!.GetValue<string>().Should().Be(TargetApiPath);
        json["offset"]!.GetValue<long>().Should().Be(40 * Kib);
        json["total"]!.GetValue<long>().Should().Be(500 * Kib);
        json["mtime"]!.GetValue<string>().Should().Be("2026-01-02T03:04:05Z");
        json["nextPart"]!.GetValue<int>().Should().Be(2);
        json["skip"]!.GetValue<long>().Should().Be(0);

        var before = handler.Requests.Count;
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);

        handler.Requests.Should().HaveCount(before, "the rewind Core calls next is what asks Dropbox");
        resumed.BytesAccepted.Should().Be(40 * Kib);
        resumed.NextPartNumber.Should().Be(2);
        resumed.Serialize().Should().Be(state);
    }

    [Fact]
    public async Task An_unknown_total_round_trips_as_null()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, _) = await WriteOnePartAsync(adapter, handler);

        JsonNode.Parse(state)!["total"].Should().BeNull();
        await using var resumed = await adapter.ResumeUploadAsync(state, Ct);
        resumed.Serialize().Should().Be(state);
    }

    public static TheoryData<string> Tampered => new()
    {
        "not json at all",
        "null",
        "{}",
        Valid(v: 2),
        Valid(sessionId: null),
        Valid(sessionId: ""),
        Valid(path: null),
        Valid(path: "/elsewhere/big.bin"),     // outside this partition's root
        Valid(path: "ps-ps/big.bin"),          // not a Dropbox API path
        Valid(path: "/ps-ps"),                 // the partition root itself
        Valid(path: "/ps-ps/../other/.psps-upload-01J-x"),   // climbs out of the root
        Valid(path: "/ps-ps/./.psps-upload-01J-x"),          // a dot segment
        Valid(path: "/ps-ps/docs/big.bin"),    // not a Core session temporary
        Valid(offset: -1),
        Valid(skip: -1),
        Valid(offset: 10, skip: 11),           // cannot skip bytes Dropbox does not hold
        Valid(offset: 100, total: 99),         // past the declared total
        Valid(nextPart: 0),
    };

    [Theory]
    [MemberData(nameof(Tampered))]
    public async Task A_corrupt_or_tampered_state_is_refused(string state)
    {
        await using var adapter = Adapter(new ScriptedHandler());

        var act = async () => await adapter.ResumeUploadAsync(state, Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("invalid upload session state");
    }

    [Fact]
    public async Task A_valid_hand_built_state_is_accepted()
    {
        await using var adapter = Adapter(new ScriptedHandler());

        await using var session = await adapter.ResumeUploadAsync(Valid(), Ct);

        session.BytesAccepted.Should().Be(10);
    }

    [Fact]
    public async Task An_out_of_order_part_after_a_resume_is_refused()
    {
        var handler = Script();
        await using var adapter = Adapter(handler);
        var (state, _) = await WriteOnePartAsync(adapter, handler);

        await using var session = await adapter.ResumeUploadAsync(state, Ct);
        var act = async () => await session.WritePartAsync(3, new MemoryStream(new byte[1]), 1, Ct);

        await act.Should().ThrowAsync<StorageException>().WithMessage("*expected part 2*");
    }

    private static string Valid(
        int v = 1,
        string? sessionId = SessionId,
        string? path = TargetApiPath,
        long offset = 10,
        long? total = null,
        int nextPart = 2,
        long skip = 0)
    {
        var json = new JsonObject
        {
            ["v"] = v,
            ["sessionId"] = sessionId,
            ["path"] = path,
            ["offset"] = offset,
            ["total"] = total,
            ["mtime"] = null,
            ["nextPart"] = nextPart,
            ["skip"] = skip,
        };

        return json.ToJsonString();
    }
}

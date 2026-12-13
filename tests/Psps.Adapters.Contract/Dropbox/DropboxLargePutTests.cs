using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using static Psps.Adapters.Contract.Dropbox.DropboxSession;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary><see cref="IStorageAdapter.PutAsync"/> above <c>SingleShotMax</c>: one internally driven upload
/// session, with Dropbox's content hash taken in flight and checked at finish. 320 KiB against 150 KiB
/// limits stands in for the brief's 320 MiB against 150 MiB.</summary>
public sealed class DropboxLargePutTests
{
    [Fact]
    public async Task A_put_above_the_single_request_limit_is_start_three_appends_and_finish()
    {
        var payload = TestBytes(320 * Kib, seed: 11);
        var handler = Script().AcceptAppends(3).WithFinish(payload.Length, HashOf(payload));
        await using var adapter = Adapter(handler);
        var content = new EofStream(payload);

        var result = await adapter.PutAsync(TargetPath, content, payload.Length, new PutOptions(), Ct);

        result.ProviderHash.Should().Be(HashOf(payload));
        result.ProviderHashKind.Should().Be("dropbox");
        result.Size.Should().Be(payload.Length);
        content.SawEof.Should().BeTrue();

        handler.RequestsMatching(WasSession("start")).Should().ContainSingle();
        var appends = handler.Appends();
        appends.Select(a => a.BodyLength).Should().Equal(AppendMax, AppendMax, 20 * Kib);
        appends.Select(a => a.CursorOffset()).Should().Equal(0, AppendMax, 2 * AppendMax);
        appends.SelectMany(a => a.Body).Should().Equal(payload);
        handler.RequestsMatching(WasSession("finish")).Should().ContainSingle();
        handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Should().BeEmpty();
    }

    /// <summary>This caller owns the session end to end, so it can hash in flight and hold Dropbox to it.</summary>
    [Fact]
    public async Task A_large_put_whose_reported_hash_disagrees_is_refused()
    {
        var payload = TestBytes(200 * Kib, seed: 12);
        var handler = Script().AcceptAppends(2).WithFinish(payload.Length, new string('0', 64));
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("content hash");
    }

    [Fact]
    public async Task A_large_put_that_fails_mid_stream_sends_nothing_further()
    {
        var payload = TestBytes(200 * Kib, seed: 13);
        var handler = Script();
        handler.On(IsSession("append_v2"), _ => Scripted.Json("null"));
        handler.On(IsSession("append_v2"), _ => DropboxTestClient.DropboxError(System.Net.HttpStatusCode.ServiceUnavailable, "service_unavailable"));
        await using var adapter = Adapter(handler);

        var act = async () => await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.RequestsMatching(WasSession("finish")).Should().BeEmpty("an abandoned Dropbox session simply expires");
    }

    [Fact]
    public async Task A_put_at_exactly_the_limit_is_still_a_single_upload()
    {
        var payload = TestBytes(AppendMax, seed: 14);
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:ONE", "big.bin", payload.Length, contentHash: HashOf(payload))));
        await using var adapter = Adapter(handler);

        await adapter.PutAsync(TargetPath, new MemoryStream(payload), payload.Length, new PutOptions(), Ct);

        handler.RequestsMatching(WasSession("start")).Should().BeEmpty();
    }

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

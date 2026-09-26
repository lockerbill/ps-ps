using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.Dropbox;

/// <summary>Every non-resumable contract method against a scripted Dropbox API (DS §7.5). What is asserted
/// is the WIRE: the endpoint, the JSON argument (in the body for RPC calls, in <c>Dropbox-API-Arg</c> for
/// content calls), and the bytes that went up.</summary>
public sealed class DropboxOperationsTests
{
    private const string FileId = "id:a4ayc_80_OEAAAAAAAAAXw";

    private static readonly DropboxResilienceOptions Ladder = DropboxTestClient.NoResilience with
    {
        MaxAttempts = 3,
        BaseDelay = TimeSpan.FromMilliseconds(10),
        MaxDelay = TimeSpan.FromMilliseconds(50),
    };

    // ---- capabilities -------------------------------------------------------

    /// <summary>Exactly what DS §7.5 names. No <c>CaseSensitive</c> (Dropbox matches names
    /// case-insensitively, so Core's sibling guard applies), no <c>UnorderedParts</c>, and no
    /// <c>RequiresUploadLength</c> — an upload session needs no declared total.</summary>
    [Fact]
    public async Task The_capability_set_is_the_one_the_spec_names()
    {
        await using var adapter = DropboxTestClient.Adapter(new ScriptedHandler());

        adapter.Capabilities.Should().Be(
            AdapterCapabilities.ServerSideMove
            | AdapterCapabilities.ServerSideCopy
            | AdapterCapabilities.ReportsQuota
            | AdapterCapabilities.RangeRead
            | AdapterCapabilities.ProviderDropboxHash
            | AdapterCapabilities.PreservesMtime);
        ProviderHashKinds.ForCapabilities(adapter.Capabilities).Should().Be("dropbox");
    }

    // ---- StatAsync ----------------------------------------------------------

    [Fact]
    public async Task StatAsync_maps_every_field_it_reads()
    {
        var client = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/a/b.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson(
                FileId, "b.txt", 4096, "/ps-ps/a/b.txt", clientModified: client, serverModified: client.AddDays(1),
                contentHash: "abc123", rev: "5f1a")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("a/b.txt"), CancellationToken.None);

        info.Should().NotBeNull();
        info!.Path.Value.Should().Be("a/b.txt");
        info.Ref.Should().Be(DropboxRefs.ToRef(FileId));
        info.IsFolder.Should().BeFalse();
        info.Size.Should().Be(4096);
        info.Modified.Should().Be(client, "client_modified is the time ps-ps set; server_modified is Dropbox's own");
        info.ProviderHash.Should().Be("abc123");
        info.ProviderHashKind.Should().Be("dropbox");
        info.ETag.Should().Be("5f1a");
        info.Md5.Should().BeNull();
        info.Sha256.Should().BeNull();

        var request = handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().ContainSingle().Which;
        request.ContentType.Should().StartWith("application/json");
        request.Header("Authorization").Should().Be("Bearer " + DropboxTestClient.AccessToken);
    }

    /// <summary>DS §5: a case-insensitive adapter reports the PROVIDER's spelling of the name, because that
    /// is the only thing Core's case-only-sibling guard can compare against. Dropbox resolves
    /// <c>report.txt</c> to the stored <c>Report.txt</c> and says so in <c>path_display</c>/<c>name</c>.</summary>
    [Fact]
    public async Task StatAsync_reports_the_providers_own_spelling()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/docs/report.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "Report.txt", 10, "/ps-ps/docs/Report.txt")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("docs/report.txt"), CancellationToken.None);

        info!.Path.Value.Should().Be("docs/Report.txt");
    }

    /// <summary>ADR-0015: a decomposed name (what a Mac hands Dropbox) is NFC before it becomes a path, or
    /// the guard's ordinal comparison would read one name as two.</summary>
    [Fact]
    public async Task StatAsync_normalises_the_providers_spelling_to_nfc()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "Café.txt", 10, "/ps-ps/Café.txt")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("café.txt"), CancellationToken.None);

        info!.Path.Value.Should().Be("Café.txt");
    }

    [Fact]
    public async Task StatAsync_of_a_folder_reports_it_as_one()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/docs"),
            _ => Scripted.Json(DropboxTestClient.FolderJson("id:F", "Docs", "/ps-ps/Docs")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("docs"), CancellationToken.None);

        info!.IsFolder.Should().BeTrue();
        info.Path.Value.Should().Be("Docs");
        info.ProviderHash.Should().BeNull();
        info.ProviderHashKind.Should().BeNull();
    }

    [Fact]
    public async Task StatAsync_of_the_partition_root_asks_for_the_root_folder()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps"),
            _ => Scripted.Json(DropboxTestClient.FolderJson("id:R", "ps-ps", "/ps-ps")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Root, CancellationToken.None);

        info!.Path.IsRoot.Should().BeTrue();
        info.IsFolder.Should().BeTrue();
    }

    [Theory]
    [InlineData("path/not_found")]
    [InlineData("path/not_folder")]
    public async Task StatAsync_of_a_missing_object_is_null_rather_than_a_failure(string summary)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => DropboxTestClient.Conflict(summary));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("gone.txt"), CancellationToken.None)).Should().BeNull();
    }

    /// <summary>A deleted-entry tombstone is not an object.</summary>
    [Fact]
    public async Task StatAsync_of_a_deleted_tombstone_is_null()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata"),
            _ => Scripted.Json("{\".tag\":\"deleted\",\"name\":\"gone.txt\",\"path_display\":\"/ps-ps/gone.txt\"}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("gone.txt"), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task A_metadata_entry_without_an_id_is_a_storage_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json("{\".tag\":\"file\",\"name\":\"x\",\"size\":1}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
    }

    [Fact]
    public async Task A_success_body_that_is_not_json_is_a_storage_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json("<html>portal</html>"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("could not be read");
    }

    [Fact]
    public async Task StatAsync_refuses_a_name_dropbox_would_refuse_without_a_request()
    {
        var handler = new ScriptedHandler().WithToken();

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(new ProviderPath("a/trailing."), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>().WithMessage("*space or a period*");
        handler.ApiRequests().Should().BeEmpty();
    }

    // ---- 401 replay ---------------------------------------------------------

    [Fact]
    public async Task A_401_on_a_bodyless_download_mints_a_fresh_token_and_replays_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "expired_access_token"));
        handler.On(DropboxTestClient.IsContent("files/download"), _ => Scripted.Bytes([1, 2, 3]));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await using (var stream = await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), null, CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, CancellationToken.None);
            copy.ToArray().Should().Equal(1, 2, 3);
        }

        handler.RequestsMatching(DropboxTestClient.WasContent("files/download")).Should().HaveCount(2);
        handler.TokenRequests().Should().HaveCount(2, "Invalidate() forced the replay onto a fresh token");
    }

    /// <summary>An RPC call's JSON body is not the caller's stream — it is rebuilt for the replay — so a
    /// metadata call replays too.</summary>
    [Fact]
    public async Task A_401_on_an_rpc_call_replays_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "expired_access_token"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "x", 1)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("x"), CancellationToken.None)).Should().NotBeNull();

        var calls = handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata"));
        calls.Should().HaveCount(2);
        calls[1].Body().GetProperty("path").GetString().Should().Be("/ps-ps/x", "the replay rebuilt the whole request");
    }

    [Fact]
    public async Task A_401_that_survives_the_replay_is_an_auth_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/get_metadata"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "invalid_access_token"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().HaveCount(2, "one replay, never a loop");
    }

    [Fact]
    public async Task A_401_on_an_upload_is_never_replayed()
    {
        var payload = Encoding.UTF8.GetBytes("forward-only");
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsContent("files/upload"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "expired_access_token"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("x.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
        handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Should().ContainSingle();
    }

    [Fact]
    public async Task A_revoked_refresh_token_fails_with_a_permanent_auth_failure()
    {
        var handler = new ScriptedHandler();
        handler.Always(
            DropboxTestClient.IsToken,
            _ => Scripted.Json("{\"error\":\"invalid_grant\",\"error_description\":\"refresh token is malformed\"}", HttpStatusCode.BadRequest));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("x"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Data[DropboxErrors.PermanentAuthKey].Should().Be(true);
        thrown.ToString().Should().NotContain(DropboxTestClient.RefreshToken);
        handler.ApiRequests().Should().BeEmpty();
    }

    // ---- PutAsync -----------------------------------------------------------

    [Fact]
    public async Task PutAsync_posts_one_upload_whose_body_is_the_content()
    {
        var payload = RandomNumberGenerator.GetBytes(1 << 20);
        var expectedHash = DropboxHashOf(payload);
        var mtime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.FromHours(2));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "big.bin", payload.Length, "/ps-ps/dir/big.bin", contentHash: expectedHash, rev: "r1")));

        await using var adapter = DropboxTestClient.Adapter(handler);
        var content = new EofTrackingStream(payload);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("dir/big.bin"), content, payload.Length, new PutOptions(ContentType: "text/plain", Mtime: mtime), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef(FileId));
        result.Size.Should().Be(payload.Length);
        result.ProviderHash.Should().Be(expectedHash);
        result.ProviderHashKind.Should().Be("dropbox");
        result.ETag.Should().Be("r1");
        result.Md5.Should().BeNull();
        content.SawEof.Should().BeTrue("the contract demands a read to a zero-length result");

        var upload = handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Should().ContainSingle().Which;
        upload.Body.Should().Equal(payload);
        upload.ContentType.Should().Be("application/octet-stream", "Dropbox takes the body as bytes whatever the caller's type");

        var arg = upload.Arg();
        arg.GetProperty("path").GetString().Should().Be("/ps-ps/dir/big.bin");
        arg.GetProperty("mode").GetString().Should().Be("overwrite");
        arg.GetProperty("autorename").GetBoolean().Should().BeFalse();
        arg.GetProperty("mute").GetBoolean().Should().BeTrue();
        arg.GetProperty("strict_conflict").GetBoolean().Should().BeFalse();
        arg.GetProperty("client_modified").GetString().Should().Be("2026-01-02T01:04:05Z", "whole seconds, UTC — Dropbox refuses fractions");
    }

    [Fact]
    public async Task PutAsync_without_an_mtime_sends_no_client_modified()
    {
        var payload = Encoding.UTF8.GetBytes("hello");
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a.txt", payload.Length, contentHash: DropboxHashOf(payload))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.PutAsync(ProviderPath.Parse("a.txt"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Single().Arg()
            .TryGetProperty("client_modified", out _).Should().BeFalse();
    }

    [Fact]
    public async Task PutAsync_of_a_name_with_non_ascii_characters_escapes_the_arg_header()
    {
        var payload = Encoding.UTF8.GetBytes("grüße");
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "Müller \"q\".txt", payload.Length, contentHash: DropboxHashOf(payload))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("Müller \"q\".txt"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        result.ProviderHashKind.Should().Be("dropbox");
        var upload = handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Single();
        upload.Header("Dropbox-API-Arg").Should().Contain("\\u00fc");
        upload.Arg().GetProperty("path").GetString().Should().Be("/ps-ps/Müller \"q\".txt");
    }

    [Fact]
    public async Task PutAsync_refuses_a_hash_that_disagrees_with_the_content()
    {
        var payload = Encoding.UTF8.GetBytes("the bytes that went up");
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a.txt", payload.Length, contentHash: new string('0', 64))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.txt"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("content hash");
    }

    /// <summary>Dropbox always reports a file's <c>content_hash</c>; an answer without one cannot be checked,
    /// and an unchecked upload is not recorded as a good blob.</summary>
    [Fact]
    public async Task PutAsync_refuses_a_response_without_a_content_hash()
    {
        var payload = Encoding.UTF8.GetBytes("unverifiable");
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/upload"), _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a.txt", payload.Length)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.txt"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("no content hash");
    }

    [Fact]
    public async Task PutAsync_refuses_a_size_that_disagrees_with_the_content()
    {
        var payload = Encoding.UTF8.GetBytes("twelve bytes");
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a.txt", payload.Length + 1, contentHash: DropboxHashOf(payload))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.txt"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("size");
    }

    /// <summary>A zero-byte file has NO blocks, so its content hash is SHA-256 of nothing (DS §7.6).</summary>
    [Fact]
    public async Task PutAsync_of_an_empty_file_checks_the_empty_hash()
    {
        var empty = Convert.ToHexStringLower(SHA256.HashData(ReadOnlySpan<byte>.Empty));
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/upload"), _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "e", 0, contentHash: empty)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.PutAsync(ProviderPath.Parse("e"), new MemoryStream(), 0, new PutOptions(), CancellationToken.None);

        result.ProviderHash.Should().Be(empty);
        handler.RequestsMatching(DropboxTestClient.WasContent("files/upload")).Single().BodyLength.Should().Be(0);
    }

    [Fact]
    public async Task PutAsync_of_content_longer_than_declared_is_refused()
    {
        var payload = Encoding.UTF8.GetBytes("more than five");
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a", 5, contentHash: DropboxHashOf(payload[..5]))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(ProviderPath.Parse("a"), new MemoryStream(payload), 5, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("longer than the declared length");
    }

    [Fact]
    public async Task PutAsync_of_content_shorter_than_declared_is_a_length_mismatch()
    {
        var payload = Encoding.UTF8.GetBytes("short");
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            DropboxTestClient.IsContent("files/upload"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a", 5, contentHash: DropboxHashOf(payload))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(ProviderPath.Parse("a"), new MemoryStream(payload), 50, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
    }

    [Fact]
    public async Task PutAsync_propagates_a_faulted_content_stream_unchanged()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsContent("files/upload"), _ => Scripted.Json("{}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a"), new FaultingStream(), 100, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<IOException>().WithMessage("the client hung up");
    }

    // ---- OpenReadAsync ------------------------------------------------------

    [Fact]
    public async Task OpenReadAsync_sends_the_arg_header_and_the_range()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => Scripted.Bytes([10, 11, 12], HttpStatusCode.PartialContent));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await using (var stream = await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), new ByteRange(10, 12), CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, CancellationToken.None);
            copy.ToArray().Should().Equal(10, 11, 12);
        }

        var download = handler.RequestsMatching(DropboxTestClient.WasContent("files/download")).Should().ContainSingle().Which;
        download.Header("Range").Should().Be("bytes=10-12");
        download.Arg().GetProperty("path").GetString().Should().Be(FileId);
        download.Header("Authorization").Should().Be("Bearer " + DropboxTestClient.AccessToken);
        download.ContentType.Should().BeNull("a download carries no body, so no Content-Type Dropbox could refuse");
    }

    [Fact]
    public async Task OpenReadAsync_with_an_open_ended_range_asks_from_the_start()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => Scripted.Bytes([1], HttpStatusCode.PartialContent));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await using (await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), new ByteRange(7, null), CancellationToken.None))
        {
        }

        handler.RequestsMatching(DropboxTestClient.WasContent("files/download")).Single().Header("Range").Should().Be("bytes=7-");
    }

    /// <summary>A 200 to a ranged request means the provider ignored the window; the whole object must not
    /// be handed to a caller who asked for ten bytes of it.</summary>
    [Fact]
    public async Task OpenReadAsync_refuses_a_ranged_read_answered_with_the_whole_object()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => Scripted.Bytes([1, 2, 3, 4], HttpStatusCode.OK));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), new ByteRange(1, 2), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("ignored the requested range");
    }

    [Fact]
    public async Task OpenReadAsync_releases_the_response_when_the_stream_is_disposed()
    {
        var body = new TrackingContent([1, 2, 3]);
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = body });

        await using var adapter = DropboxTestClient.Adapter(handler);

        var stream = await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), null, CancellationToken.None);
        body.Disposed.Should().BeFalse();

        await stream.DisposeAsync();

        body.Disposed.Should().BeTrue();
    }

    [Fact]
    public async Task OpenReadAsync_of_a_missing_object_is_a_not_found()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsContent("files/download"), _ => DropboxTestClient.Conflict("path/not_found"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.OpenReadAsync(DropboxRefs.ToRef(FileId), null, CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
    }

    // ---- MoveAsync / CopyAsync ----------------------------------------------

    [Fact]
    public async Task MoveAsync_moves_by_id_and_returns_the_destinations_own_hash()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/move_v2"),
            _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson(FileId, "b.txt", 3, "/ps-ps/new/b.txt", contentHash: "hhh"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("new/b.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef(FileId), "a Dropbox id survives a move");
        result.ProviderHash.Should().Be("hhh");
        result.ProviderHashKind.Should().Be("dropbox");

        var body = handler.RequestsMatching(DropboxTestClient.WasRpc("files/move_v2")).Should().ContainSingle().Which.Body();
        body.GetProperty("from_path").GetString().Should().Be(FileId);
        body.GetProperty("to_path").GetString().Should().Be("/ps-ps/new/b.txt");
        body.GetProperty("autorename").GetBoolean().Should().BeFalse();
    }

    /// <summary>Dropbox never overwrites on a move: it answers <c>to/conflict/file</c>. That is ADR-0021's
    /// case — the file carrying the name is content the caller asked to replace — so it is statted,
    /// deleted BY ID, and the move tried exactly once more.</summary>
    [Fact]
    public async Task MoveAsync_clears_a_file_occupying_the_destination_and_retries_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/b.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9)));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2", "path", "id:OCCUPANT"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9))));
        handler.On(
            DropboxTestClient.IsRpc("files/move_v2"),
            _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson(FileId, "b.txt", 3, contentHash: "hhh"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef(FileId));
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/move_v2")).Should().HaveCount(2);
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle()
            .Which.Body().GetProperty("path").GetString().Should().Be("id:OCCUPANT");
    }

    /// <summary>A FOLDER is never cleared (ADR-0021): deleting it would take its whole subtree. The move is
    /// refused and nothing — not even a stat — follows.</summary>
    [Fact]
    public async Task MoveAsync_refuses_a_folder_occupying_the_destination_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/folder"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("folder");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/move_v2")).Should().ContainSingle();
    }

    /// <summary>The summary said "file", but by the time the adapter looks a folder is there. The stat is
    /// the authority: a folder is still never cleared.</summary>
    [Fact]
    public async Task MoveAsync_refuses_when_the_occupant_turns_out_to_be_a_folder()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FolderJson("id:DIR", "b")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    /// <summary>The retry trap the ledger warned about. A move whose 200 was lost in transit is retried by
    /// the pipeline; the retry finds the destination occupied — by the object that was just moved there.
    /// Clearing that "occupant" would delete the caller's own file. The id says it is ours: the move already
    /// happened, and it is reported as done.</summary>
    [Fact]
    public async Task MoveAsync_whose_first_answer_was_lost_does_not_delete_the_moved_object()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Throw(DropboxTestClient.IsRpc("files/move_v2"), () => new HttpRequestException("connection reset"));
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/b.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "b.txt", 3, contentHash: "hhh")));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: Ladder, timeProvider: new RecordingTimeProvider());

        var result = await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef(FileId));
        result.ProviderHash.Should().Be("hhh");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty("the occupant IS the moved object");
    }

    /// <summary>The same trap on the SECOND attempt: the occupant is cleared, the retried move succeeds but
    /// its answer is lost, the pipeline retries it, and Dropbox finds the moved object at the destination.
    /// That is success, and the occupant is never cleared twice.</summary>
    [Fact]
    public async Task MoveAsync_whose_retry_after_clearing_lost_its_answer_is_still_a_success()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9)));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9))));
        handler.Throw(DropboxTestClient.IsRpc("files/move_v2"), () => new HttpRequestException("connection reset"));
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "b.txt", 3, contentHash: "hhh")));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: Ladder, timeProvider: new RecordingTimeProvider());

        var result = await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef(FileId));
        result.ProviderHash.Should().Be("hhh");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle("an occupant is cleared at most once");
    }

    /// <summary>A second conflict after clearing, with somebody ELSE's file now at the name, surfaces: there
    /// is never a second clearing.</summary>
    [Fact]
    public async Task MoveAsync_never_clears_the_destination_twice()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9)));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:OCCUPANT", "b.txt", 9))));
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:SOMEONE_ELSE", "b.txt", 1)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle();
    }

    [Fact]
    public async Task MoveAsync_onto_a_name_nothing_holds_surfaces_the_conflict()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => DropboxTestClient.Conflict("path/not_found"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("b"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/move_v2")).Should().ContainSingle();
    }

    /// <summary>Dropbox resolves <c>report.txt</c> to a DIFFERENT live file called <c>Report.txt</c>. That is
    /// not the name the caller asked to replace — ps-ps' own tree holds them as two objects — so the move is
    /// refused as a conflict and nothing is deleted (FS §7, ADR-0021).</summary>
    [Fact]
    public async Task MoveAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.Always(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/x/report.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:SIBLING", "Report.txt", 9, "/ps-ps/x/Report.txt")));
        handler.Always(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:SIBLING", "Report.txt", 9))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("x/report.txt"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("report.txt", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/move_v2")).Should().ContainSingle();
    }

    /// <summary>A case-only rename of the SAME file (<c>Report.txt</c> to <c>report.txt</c>) that Dropbox
    /// answers with <c>to/conflict/file</c> finds the file itself at the destination, still spelled the old
    /// way. That is not a move that already happened — the name the caller asked for is not there — and the
    /// only object at the name is the caller's own: refused as a conflict, nothing deleted.</summary>
    [Fact]
    public async Task MoveAsync_a_refused_case_only_rename_of_the_same_file_is_a_conflict_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.Always(
            DropboxTestClient.IsRpc("files/get_metadata"),
            _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "Report.txt", 3, "/ps-ps/x/Report.txt")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("x/report.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    /// <summary>A conflict with a file ANCESTOR is not a name collision ADR-0021 authorises clearing.</summary>
    [Fact]
    public async Task MoveAsync_under_a_file_ancestor_is_refused_without_clearing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/move_v2"), _ => DropboxTestClient.Conflict("to/conflict/file_ancestor"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("f/b"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/get_metadata")).Should().BeEmpty();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    [Fact]
    public async Task CopyAsync_copies_by_id_and_returns_the_copys_own_id_and_hash()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("files/copy_v2"),
            _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:COPY", "c.txt", 3, contentHash: "hhh"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.CopyAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("c.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:COPY"));
        result.ProviderHash.Should().Be("hhh");
        result.ProviderHashKind.Should().Be("dropbox");

        var body = handler.RequestsMatching(DropboxTestClient.WasRpc("files/copy_v2")).Should().ContainSingle().Which.Body();
        body.GetProperty("from_path").GetString().Should().Be(FileId);
        body.GetProperty("to_path").GetString().Should().Be("/ps-ps/c.txt");
        body.GetProperty("autorename").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task CopyAsync_clears_a_file_occupying_the_destination_and_retries_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/copy_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson("id:OLD", "c.txt", 1)));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2", "path", "id:OLD"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:OLD", "c.txt", 1))));
        handler.On(
            DropboxTestClient.IsRpc("files/copy_v2"),
            _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:COPY", "c.txt", 3, contentHash: "hhh"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var result = await adapter.CopyAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("c.txt"), CancellationToken.None);

        result.Ref.Should().Be(DropboxRefs.ToRef("id:COPY"));
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/copy_v2")).Should().HaveCount(2);
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle();
    }

    [Fact]
    public async Task CopyAsync_refuses_a_folder_at_the_destination_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/copy_v2"), _ => DropboxTestClient.Conflict("to/conflict/folder"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("c"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("folder");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    [Fact]
    public async Task CopyAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/copy_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.Always(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/x/report.txt"),
            _ => Scripted.Json(DropboxTestClient.FileJson("id:SIBLING", "Report.txt", 9, "/ps-ps/x/Report.txt")));
        handler.Always(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson("id:SIBLING", "Report.txt", 9))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("x/report.txt"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageConflictException>()).Which.Message.Should().Contain("only by case");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/copy_v2")).Should().ContainSingle();
    }

    /// <summary>Copying a file onto its own name finds ITSELF at the destination. Clearing it would delete
    /// the source; the copy is refused instead.</summary>
    [Fact]
    public async Task CopyAsync_onto_its_own_name_never_deletes_the_source()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/copy_v2"), _ => DropboxTestClient.Conflict("to/conflict/file"));
        handler.On(DropboxTestClient.IsRpc("files/get_metadata"), _ => Scripted.Json(DropboxTestClient.FileJson(FileId, "a.txt", 3)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(DropboxRefs.ToRef(FileId), ProviderPath.Parse("a.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>();
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    // ---- DeleteAsync --------------------------------------------------------

    [Fact]
    public async Task DeleteAsync_deletes_by_id()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FileJson(FileId, "a", 1))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.DeleteAsync(DropboxRefs.ToRef(FileId), CancellationToken.None);

        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle()
            .Which.Body().GetProperty("path").GetString().Should().Be(FileId);
    }

    [Theory]
    [InlineData("path_lookup/not_found")]
    [InlineData("path/not_found")]
    public async Task DeleteAsync_of_something_already_gone_is_a_success(string summary)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => DropboxTestClient.Conflict(summary));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.DeleteAsync(DropboxRefs.ToRef(FileId), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    // ---- EnsureFolderAsync --------------------------------------------------

    [Fact]
    public async Task EnsureFolderAsync_creates_every_level()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FolderJson("id:F", "x"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);

        var creates = handler.RequestsMatching(DropboxTestClient.WasRpc("files/create_folder_v2"));
        creates.Select(r => r.Body().GetProperty("path").GetString()).Should().Equal("/ps-ps", "/ps-ps/a", "/ps-ps/a/b");
        creates[0].Body().GetProperty("autorename").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task EnsureFolderAsync_treats_an_existing_folder_as_success()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => DropboxTestClient.Conflict("path/conflict/folder"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/a"),
            _ => Scripted.Json(DropboxTestClient.FolderJson("id:A", "a", "/ps-ps/a")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("a"), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    /// <summary>ADR-0025: Dropbox matches names case-insensitively, so <c>path/conflict/folder</c> for
    /// <c>Docs</c> may mean a folder called <c>docs</c> — a DIFFERENT folder in ps-ps' tree. The existing
    /// folder's own spelling is read back and compared ordinally (NFC): a case-only match is a
    /// <see cref="StorageConflictException"/>, and nothing below it is created.</summary>
    [Fact]
    public async Task EnsureFolderAsync_refuses_a_folder_that_exists_only_under_a_case_variant_and_creates_nothing_below_it()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => DropboxTestClient.Conflict("path/conflict/folder"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/Docs"),
            _ => Scripted.Json(DropboxTestClient.FolderJson("id:D", "docs", "/ps-ps/docs")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs/sub"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("Docs");
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/create_folder_v2"))
            .Select(r => r.Body().GetProperty("path").GetString())
            .Should().NotContain("/ps-ps/Docs/sub", "nothing is created under the refused level");
    }

    [Fact]
    public async Task EnsureFolderAsync_accepts_a_folder_that_exists_under_exactly_the_requested_spelling()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => DropboxTestClient.Conflict("path/conflict/folder"));
        handler.On(
            DropboxTestClient.IsRpc("files/get_metadata", "path", "/ps-ps/Docs"),
            _ => Scripted.Json(DropboxTestClient.FolderJson("id:D", "Docs", "/ps-ps/Docs")));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs"), CancellationToken.None);
    }

    /// <summary>A FILE sitting where a folder must go is not "somebody got there first".</summary>
    [Fact]
    public async Task EnsureFolderAsync_lets_a_file_in_the_way_surface()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/create_folder_v2", "path", "/ps-ps"), _ => DropboxTestClient.Conflict("path/conflict/folder"));
        handler.On(DropboxTestClient.IsRpc("files/create_folder_v2", "path", "/ps-ps/a"), _ => DropboxTestClient.Conflict("path/conflict/file"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("a"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
    }

    [Fact]
    public async Task Sixteen_concurrent_ensures_create_each_level_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FolderJson("id:F", "x"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None)));

        handler.RequestsMatching(DropboxTestClient.WasRpc("files/create_folder_v2")).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_folder_the_adapter_deleted_is_created_again_next_time()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/create_folder_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FolderJson("id:F", "x"))));
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([])));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FolderJson("id:F", "a"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a"), CancellationToken.None);
        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);
        await adapter.EnsureFolderAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.RequestsMatching(DropboxTestClient.WasRpc("files/create_folder_v2"))
            .Count(r => r.Body().GetProperty("path").GetString() == "/ps-ps/a").Should().Be(2);
    }

    // ---- DeleteFolderIfEmptyAsync -------------------------------------------

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_deletes_only_an_empty_folder()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([])));
        handler.On(DropboxTestClient.IsRpc("files/delete_v2"), _ => Scripted.Json(DropboxTestClient.Wrapped(DropboxTestClient.FolderJson("id:F", "a"))));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        var list = handler.RequestsMatching(DropboxTestClient.WasRpc("files/list_folder")).Should().ContainSingle().Which.Body();
        list.GetProperty("path").GetString().Should().Be("/ps-ps/a");
        list.GetProperty("limit").GetInt32().Should().Be(1);
        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().ContainSingle()
            .Which.Body().GetProperty("path").GetString().Should().Be("/ps-ps/a");
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_leaves_an_occupied_folder_alone()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([DropboxTestClient.FileJson("id:X", "x", 1)])));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    /// <summary>An empty first page that still says <c>has_more</c> is not proof of an empty folder.</summary>
    [Fact]
    public async Task DeleteFolderIfEmptyAsync_does_not_trust_an_empty_page_that_has_more()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("files/list_folder"), _ => Scripted.Json(DropboxTestClient.ListJson([], hasMore: true)));

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.RequestsMatching(DropboxTestClient.WasRpc("files/delete_v2")).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_never_throws()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("files/list_folder"), _ => DropboxTestClient.DropboxError(HttpStatusCode.InternalServerError, "internal_error"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_leaves_the_partition_root_alone()
    {
        var handler = new ScriptedHandler().WithToken();

        await using var adapter = DropboxTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Root, CancellationToken.None);

        handler.ApiRequests().Should().BeEmpty();
    }

    // ---- quota and health ---------------------------------------------------

    [Fact]
    public async Task GetQuotaAsync_maps_an_individual_allocation()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.SpaceUsage(1250, 5000));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(5000, 1250));

        var request = handler.RequestsMatching(DropboxTestClient.WasRpc("users/get_space_usage")).Single();
        request.BodyText.Should().Be("null", "a no-argument RPC call sends JSON null");
    }

    /// <summary>A team allocation is the TEAM's space: capacity and usage are both read from the team,
    /// because comparing a team-wide capacity with one user's usage would over-state the free space by
    /// everything the rest of the team holds.</summary>
    [Fact]
    public async Task GetQuotaAsync_maps_a_team_allocation_to_the_teams_space()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("users/get_space_usage"),
            _ => Scripted.Json("{\"used\":100,\"allocation\":{\".tag\":\"team\",\"used\":7000,\"allocated\":10000,\"user_within_team_space_allocated\":0,\"user_within_team_space_limit_type\":{\".tag\":\"off\"}}}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(10000, 7000));
    }

    /// <summary>A team member with a space limit of their own is bounded by THAT, and by their own usage.</summary>
    [Fact]
    public async Task GetQuotaAsync_of_a_team_member_with_a_limit_reports_the_members_space()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            DropboxTestClient.IsRpc("users/get_space_usage"),
            _ => Scripted.Json("{\"used\":100,\"allocation\":{\".tag\":\"team\",\"used\":7000,\"allocated\":10000,\"user_within_team_space_allocated\":2000,\"user_within_team_space_limit_type\":{\".tag\":\"stop_sync\"}}}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(2000, 100));
    }

    [Fact]
    public async Task GetQuotaAsync_of_an_unknown_allocation_reports_only_the_usage()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("users/get_space_usage"), _ => Scripted.Json("{\"used\":100,\"allocation\":{\".tag\":\"other\"}}"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(null, 100));
    }

    /// <summary>The quota read retries (a caller is waiting on it), the health probe does not (it is a
    /// cadence-driven sample). One 503 tells the two apart.</summary>
    [Fact]
    public async Task One_503_fails_the_health_check_but_the_quota_read_rides_it_out()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable"));
        handler.On(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.DropboxError(HttpStatusCode.ServiceUnavailable, "service_unavailable"));
        handler.Always(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.SpaceUsage(1250, 5000));

        await using var adapter = DropboxTestClient.Adapter(handler, resilience: Ladder, timeProvider: new RecordingTimeProvider());

        var health = await adapter.CheckHealthAsync(CancellationToken.None);
        health.Ok.Should().BeFalse();
        health.Error.Should().NotBeNullOrEmpty();
        handler.RequestsMatching(DropboxTestClient.WasRpc("users/get_space_usage")).Should().ContainSingle("the health probe does not retry");

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(5000, 1250));
        handler.RequestsMatching(DropboxTestClient.WasRpc("users/get_space_usage")).Should().HaveCount(3);
    }

    [Fact]
    public async Task CheckHealthAsync_reports_the_quota_it_read()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.SpaceUsage(1, 2));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Should().Be(new HealthResult(true, null, new QuotaInfo(2, 1)));
    }

    /// <summary>A refused credential is THROWN, never reported: only a thrown auth failure flips the
    /// partition to unreachable on the first sweep (FS §4.3).</summary>
    [Fact]
    public async Task CheckHealthAsync_lets_an_auth_failure_propagate()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(DropboxTestClient.IsRpc("users/get_space_usage"), _ => DropboxTestClient.DropboxError(HttpStatusCode.Unauthorized, "invalid_access_token"));

        await using var adapter = DropboxTestClient.Adapter(handler);

        var act = async () => await adapter.CheckHealthAsync(CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    // ---- helpers ------------------------------------------------------------

    private static string DropboxHashOf(byte[] data)
    {
        var hash = new DropboxContentHash();
        hash.Append(data);
        return hash.FinishHex();
    }

    /// <summary>Records whether a read ever came back empty — the contract's end-of-stream signal.</summary>
    private sealed class EofTrackingStream(byte[] data) : MemoryStream(data)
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

    private sealed class FaultingStream : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => 0; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new IOException("the client hung up");

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(new IOException("the client hung up"));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TrackingContent(byte[] data) : ByteArrayContent(data)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

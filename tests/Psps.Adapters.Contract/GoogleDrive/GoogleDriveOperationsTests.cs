using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Every non-resumable operation of the Drive adapter against a <see cref="ScriptedHandler"/>: the
/// exact requests that go out and the exact <see cref="ObjectInfo"/>/<see cref="PutResult"/> that come back
/// (DS §7.3). The contract suite cannot run against Drive without a live account, so this is where the
/// operation mapping is pinned.</summary>
public sealed class GoogleDriveOperationsTests
{
    private const string RootId = GoogleDriveTestClient.RootFolderId;

    private static readonly DateTimeOffset Modified = DateTimeOffset.Parse("2026-03-04T05:06:07Z", CultureInfo.InvariantCulture);

    // ---- stat ---------------------------------------------------------------

    [Fact]
    public async Task StatAsync_reports_size_hashes_and_mtime()
    {
        const string Md5 = "5d41402abc4b2a76b9719d911017c592";
        const string Sha = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "file.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
                [GoogleDriveTestClient.FileJson("id-file", "file.bin", size: 5, md5: Md5, sha256: Sha, modified: Modified)])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("file.bin"), CancellationToken.None);

        info.Should().NotBeNull();
        info!.Size.Should().Be(5);
        info.IsFolder.Should().BeFalse();
        info.Md5.Should().Be(Md5);
        info.Sha256.Should().Be(Sha);
        info.ProviderHash.Should().Be(Md5);
        info.ProviderHashKind.Should().Be("md5", "Drive's md5Checksum is a plain MD5 of the stored bytes (ADR-0016)");
        info.Modified.Should().Be(Modified);
        GoogleDriveRefs.FromRef(info.Ref).Should().Be("id-file");
    }

    /// <summary>Drive has returned a <c>sha256Checksum</c> since 2023, but only for content it has finished
    /// hashing — a file uploaded by another tool may have none. The per-object value is recorded when it is
    /// there; the partition's <c>provider_hash_kind</c> stays <c>md5</c>, which Drive always has.</summary>
    [Fact]
    public async Task StatAsync_leaves_sha256_null_when_Drive_reports_none()
    {
        const string Md5 = "5d41402abc4b2a76b9719d911017c592";

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "file.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
                [GoogleDriveTestClient.FileJson("id-file", "file.bin", size: 5, md5: Md5)])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("file.bin"), CancellationToken.None);

        info!.Sha256.Should().BeNull();
        info.ProviderHashKind.Should().Be("md5");
    }

    [Fact]
    public async Task StatAsync_of_a_missing_object_is_null()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListNamedIn(RootId, "gone.bin"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("gone.bin"), CancellationToken.None)).Should().BeNull();
    }

    /// <summary>A folder nobody has ever written to does not exist on Drive, so neither does anything under
    /// it. That is a null stat, not a failure.</summary>
    [Fact]
    public async Task StatAsync_under_a_folder_that_does_not_exist_is_null()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.ListNamedIn(RootId, "nope"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("nope/file.bin"), CancellationToken.None)).Should().BeNull();
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty("a stat never creates a folder");
    }

    /// <summary>Drive's by-name lookup may match regardless of case, so a stat of <c>Report.txt</c> can list
    /// an older <c>report.txt</c> too. The object at this path is the one spelled EXACTLY as asked (ordinal,
    /// NFC), as <c>ResolveSegmentAsync</c> already does for folders (ADR-0031).</summary>
    [Fact]
    public async Task StatAsync_prefers_the_exact_spelling_over_an_older_case_variant()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "Report.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("id-lower", "report.txt", size: 1, created: Modified),
                GoogleDriveTestClient.FileJson("id-exact", "Report.txt", size: 2, created: Modified.AddDays(1)),
            ])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("Report.txt"), CancellationToken.None);

        info!.Path.Value.Should().Be("Report.txt");
        GoogleDriveRefs.FromRef(info.Ref).Should().Be("id-exact");
        info.Size.Should().Be(2);
    }

    /// <summary>With no exact spelling among the matches the stat still answers, with the oldest of all, and
    /// reports the provider's own spelling: that is what lets the upload guard see the case difference.</summary>
    [Fact]
    public async Task StatAsync_falls_back_to_the_oldest_match_when_none_is_exact()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "REPORT.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("id-newer", "Report.txt", size: 2, created: Modified.AddDays(1)),
                GoogleDriveTestClient.FileJson("id-older", "report.txt", size: 1, created: Modified),
            ])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("REPORT.txt"), CancellationToken.None);

        info!.Path.Value.Should().Be("report.txt");
        GoogleDriveRefs.FromRef(info.Ref).Should().Be("id-older");
    }

    [Fact]
    public async Task StatAsync_of_the_partition_root_reports_a_folder()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Root, CancellationToken.None);

        info.Should().NotBeNull();
        info!.IsFolder.Should().BeTrue();
        GoogleDriveRefs.FromRef(info.Ref).Should().Be(RootId);
    }

    // ---- put ----------------------------------------------------------------

    [Fact]
    public async Task PutAsync_sends_one_multipart_post_carrying_the_content_byte_for_byte()
    {
        var payload = new byte[1 << 20];
        Random.Shared.NextBytes(payload);
        var md5 = Convert.ToHexStringLower(MD5.HashData(payload));

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.IsMultipartUpload,
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "file.bin", size: payload.Length, md5: md5)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var content = new EofRecordingStream(payload);
        var result = await adapter.PutAsync(
            ProviderPath.Parse("file.bin"),
            content,
            payload.Length,
            new PutOptions(ContentType: "text/plain", Mtime: Modified),
            CancellationToken.None);

        result.Size.Should().Be(payload.Length);
        result.Md5.Should().Be(md5);
        result.ProviderHash.Should().Be(md5);
        result.ProviderHashKind.Should().Be("md5");
        GoogleDriveRefs.FromRef(result.Ref).Should().Be("id-new");

        content.ReadToEof.Should().BeTrue("Core's hashing stream finalises the blob hash on the zero-length read");

        var upload = handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Should().ContainSingle().Which;
        var parts = upload.Parts();
        parts.Should().HaveCount(2, "one metadata part and one media part");
        parts[1].BodyMd5.Should().Be(md5, "the media part is the caller's content, unaltered");

        var metadata = JsonDocument.Parse(parts[0].Body).RootElement;
        metadata.GetProperty("name").GetString().Should().Be("file.bin");
        metadata.GetProperty("parents").EnumerateArray().Select(p => p.GetString()).Should().Equal(RootId);
        metadata.GetProperty("mimeType").GetString().Should().Be("text/plain");
        metadata.GetProperty("modifiedTime").GetString().Should().Be("2026-03-04T05:06:07.000Z");
    }

    /// <summary>Drive would otherwise sniff the name and can decide a <c>.csv</c> is a Google Sheet, which is
    /// not a file ps-ps could ever read back byte-for-byte (ADR-0002).</summary>
    [Fact]
    public async Task PutAsync_declares_an_explicit_mime_type_when_the_caller_gave_none()
    {
        var payload = new byte[16];
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsMultipartUpload, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "a.csv", size: 16)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.PutAsync(ProviderPath.Parse("a.csv"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        var parts = handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Single().Parts();
        JsonDocument.Parse(parts[0].Body).RootElement.GetProperty("mimeType").GetString()
            .Should().Be("application/octet-stream");
    }

    /// <summary>User metadata is deliberately NOT persisted on Drive (DS §7.3 ruling): <c>appProperties</c>
    /// cap a key and value at 124 bytes together, so a round trip would silently truncate metadata the index
    /// already holds losslessly.</summary>
    [Fact]
    public async Task PutAsync_does_not_send_user_metadata()
    {
        var payload = new byte[8];
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsMultipartUpload, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "a.bin", size: 8)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.PutAsync(
            ProviderPath.Parse("a.bin"),
            new MemoryStream(payload),
            payload.Length,
            new PutOptions(UserMeta: new Dictionary<string, string> { ["colour"] = "chartreuse" }),
            CancellationToken.None);

        var metadata = handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Single().Parts()[0].BodyText;
        metadata.Should().NotContain("chartreuse").And.NotContain("appProperties");
    }

    /// <summary>A client disconnect is the caller's error, not a provider error. The adapter rethrows it
    /// unchanged instead of whatever protocol-level failure the truncated body provoked, and nothing about
    /// the failed upload is reported as a created file.</summary>
    [Fact]
    public async Task PutAsync_propagates_a_content_stream_fault_unchanged()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(GoogleDriveTestClient.IsMultipartUpload, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "a.bin", size: 64)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.bin"), new ThrowingStream(), 64, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<ThrowingStreamException>();
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty("nothing completed a files.create");
    }

    /// <summary>A body that ends early is a length mismatch, reported as such rather than as whatever the
    /// truncated request provoked.</summary>
    [Fact]
    public async Task PutAsync_reports_a_short_content_stream_as_a_length_mismatch()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(GoogleDriveTestClient.IsMultipartUpload, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "a.bin", size: 64)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.bin"), new MemoryStream(new byte[8]), 64, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("length mismatch");
    }

    /// <summary>Drive's answer is checked against the hash the adapter took in flight: a silently corrupted
    /// upload must not be recorded as a good blob.</summary>
    [Fact]
    public async Task PutAsync_refuses_a_provider_md5_that_disagrees_with_the_content()
    {
        var payload = new byte[64];
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(
            GoogleDriveTestClient.IsMultipartUpload,
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-new", "a.bin", size: 64, md5: new string('0', 32))));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("md5Checksum does not match");
    }

    /// <summary>The global constraint: a Drive call throws only <see cref="StorageException"/> subtypes.
    /// Reading the upload's response body happens AFTER the pipeline has returned, so it needs mapping of its
    /// own — and a 2xx carrying something that is not Drive's JSON is exactly the proxy/captive-portal case
    /// the scrubber exists for.</summary>
    [Fact]
    public async Task PutAsync_maps_a_success_response_whose_body_is_not_json()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.Always(
            GoogleDriveTestClient.IsMultipartUpload,
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<html><body>You are behind a captive portal.</body></html>", Encoding.UTF8, "text/html"),
            });

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("a.bin"), new MemoryStream(new byte[16]), 16, new PutOptions(), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Provider.Should().Be("gdrive");
        thrown.Message.Should().Contain("put object");
    }

    /// <summary>Same rule on the download: the body is opened after the pipeline has returned, so a
    /// connection that dies between the headers and the first byte must still surface as a
    /// <see cref="StorageException"/> — and the response must not be left holding a connection.</summary>
    [Fact]
    public async Task OpenReadAsync_maps_a_body_that_cannot_be_opened()
    {
        var content = new FaultingContent();

        var handler = new ScriptedHandler().WithToken();
        handler.Always(GoogleDriveTestClient.IsMedia, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.OpenReadAsync(GoogleDriveRefs.ToRef("id-file"), null, CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Provider.Should().Be("gdrive");
        thrown.Message.Should().Contain("open object");
        content.Disposed.Should().BeTrue("a response whose body never opened still owns a connection");
    }

    /// <summary>Above <see cref="GoogleDriveLimits.MultipartMax"/> the put hands over to the resumable
    /// protocol — <see cref="GoogleDriveLargePutTests"/> has the wire traffic; the point here is only that
    /// the multipart POST is no longer the one that goes out.</summary>
    [Fact]
    public async Task PutAsync_above_the_multipart_limit_takes_the_resumable_path()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot()
            .WithResumableSession(DriveSession.SessionUri);
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Put, DriveSession.SessionUri), _ => Scripted.Incomplete(0));
        handler.Always(GoogleDriveTestClient.IsSession(HttpMethod.Delete, DriveSession.SessionUri), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var size = GoogleDriveLimits.Default.MultipartMax + 1;
        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("big.bin"), new MemoryStream(), size, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageException>("the content stream is empty, so the part is short");
        handler.RequestsMatching(GoogleDriveTestClient.WasResumableInitiate).Should().ContainSingle();
        handler.RequestsMatching(GoogleDriveTestClient.WasMultipartUpload).Should().BeEmpty();
    }

    // ---- read ---------------------------------------------------------------

    [Fact]
    public async Task OpenReadAsync_sends_the_range_header_and_streams_the_body()
    {
        var payload = "0123456789abcdefghij"u8.ToArray();

        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsMedia, _ => Scripted.Bytes(payload[10..20], HttpStatusCode.PartialContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await using (var stream = await adapter.OpenReadAsync(GoogleDriveRefs.ToRef("id-file"), new ByteRange(10, 19), CancellationToken.None))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, CancellationToken.None);
            buffer.ToArray().Should().Equal(payload[10..20]);
        }

        var request = handler.RequestsMatching(r => r.Query.Contains("alt=media", StringComparison.Ordinal)).Should().ContainSingle().Which;
        request.Header("Range").Should().Be("bytes=10-19");
        request.Path.Should().EndWith("/drive/v3/files/id-file");
    }

    [Fact]
    public async Task OpenReadAsync_without_a_range_sends_no_range_header()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsMedia, _ => Scripted.Bytes([1, 2, 3]));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await using var stream = await adapter.OpenReadAsync(GoogleDriveRefs.ToRef("id-file"), null, CancellationToken.None);

        handler.RequestsMatching(r => r.Query.Contains("alt=media", StringComparison.Ordinal)).Single().Header("Range").Should().BeNull();
    }

    /// <summary>Without this, a caller doing the obvious <c>await using var s = await OpenReadAsync(...)</c>
    /// would leak a connection per read and eventually stall on the handler's connection pool.</summary>
    [Fact]
    public async Task Disposing_the_read_stream_disposes_the_response()
    {
        var payload = new byte[8];
        var tracked = new DisposeTrackingContent(payload);

        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsMedia, _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = tracked });

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var stream = await adapter.OpenReadAsync(GoogleDriveRefs.ToRef("id-file"), null, CancellationToken.None);
        tracked.Disposed.Should().BeFalse();

        await stream.DisposeAsync();

        tracked.Disposed.Should().BeTrue();
    }

    // ---- move / copy --------------------------------------------------------

    /// <summary>Drive has no atomic rename-over: <c>files.update</c> happily leaves a second file with the
    /// same name in the folder, and the adapter's own oldest-wins rule would then keep answering with the
    /// object that was supposed to be replaced. So the destination is cleared first and the update follows
    /// (DS §7.3 ruling).</summary>
    [Fact]
    public async Task MoveAsync_clears_the_destination_then_reparents_and_renames()
    {
        const string Md5 = "098f6bcd4621d373cade4e832627b4f6";

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "dest", "fldr-dest", times: int.MaxValue);
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            "{\"kind\":\"drive#file\",\"id\":\"id-src\",\"parents\":[\"fldr-src\",\"fldr-dest\"]}"));
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-dest", "there.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("id-occupant-a", "there.bin", size: 1),
                GoogleDriveTestClient.FileJson("id-occupant-b", "there.bin", size: 2),
            ])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsUpdate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-src", "there.bin", md5: Md5)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("dest/there.bin"), CancellationToken.None);

        result.Should().Be(new TransferResult(GoogleDriveRefs.ToRef("id-src"), Md5, "md5"));

        // Every same-named sibling goes, not just the oldest: after the call, the name identifies exactly
        // one object.
        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Select(r => r.Path.Split('/')[^1])
            .Should().BeEquivalentTo(["id-occupant-a", "id-occupant-b"]);

        var update = handler.RequestsMatching(r => r.Method == HttpMethod.Patch).Should().ContainSingle().Which;
        update.Path.Should().EndWith("/drive/v3/files/id-src");
        update.QueryValue("addParents").Should().Be("fldr-dest");
        update.QueryValue("removeParents").Should().Be("fldr-src", "the destination parent is not removed from itself");
        JsonDocument.Parse(update.DecodedBody).RootElement.GetProperty("name").GetString().Should().Be("there.bin");
    }

    /// <summary>ADR-0021 authorises clearing a name COLLISION, not a tree. <c>files.delete</c> of a Drive
    /// folder permanently deletes the folder and everything under it, which is not something the caller's
    /// "overwrite this name" ever asked for — so a folder occupying the destination is refused, loudly, and
    /// nothing is deleted at all. The listing is judged in full before the first delete goes out, so a
    /// destination holding a file AND a folder of the same name costs no deletes either.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MoveAsync_refuses_a_folder_occupant_and_deletes_nothing(bool alsoAFile)
    {
        var occupants = alsoAFile
            ? new[]
            {
                GoogleDriveTestClient.FileJson("id-occupant-file", "there.bin", size: 1),
                GoogleDriveTestClient.FileJson("id-occupant-folder", "there.bin", GoogleDriveLimits.FolderMime),
            }
            : [GoogleDriveTestClient.FileJson("id-occupant-folder", "there.bin", GoogleDriveLimits.FolderMime)];

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "dest", "fldr-dest", times: int.MaxValue);
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            "{\"kind\":\"drive#file\",\"id\":\"id-src\",\"parents\":[\"fldr-src\"]}"));
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-dest", "there.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(occupants)));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsUpdate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-src", "there.bin")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("dest/there.bin"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Message.Should().Contain("folder");
        thrown.Message.Should().NotContain(GoogleDriveTestClient.AccessToken)
            .And.NotContain(GoogleDriveTestClient.RefreshToken)
            .And.NotContain(GoogleDriveTestClient.ClientSecret);
        thrown.Message.Should().NotContain("there.bin", "a refusal names the conflict, not the user's path");

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should()
            .BeEmpty("files.delete of a folder would take its whole subtree with it");
        handler.RequestsMatching(r => r.Method == HttpMethod.Patch).Should()
            .BeEmpty("the move failed rather than leaving two children of one name");
    }

    /// <summary>The copy half of the same rule.</summary>
    [Fact]
    public async Task CopyAsync_refuses_a_folder_occupant_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            GoogleDriveTestClient.FileJson("id-src", "src.bin", modified: Modified)));
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "copy.bin"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
                [GoogleDriveTestClient.FileJson("id-occupant-folder", "copy.bin", GoogleDriveLimits.FolderMime)])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsCopy, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-copy", "copy.bin")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("copy.bin"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("folder");

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty();
        handler.RequestsMatching(r => r.Path.EndsWith("/copy", StringComparison.Ordinal)).Should().BeEmpty();
    }

    /// <summary>Drive's by-name lookup can hand back a DIFFERENT live file whose name differs only by case
    /// (<c>Report.txt</c> for <c>report.txt</c>). That is not the name the caller asked to replace — ps-ps'
    /// own tree holds them as two objects — so the move is refused as a conflict before anything is deleted
    /// or renamed (FS §7, ADR-0021).</summary>
    [Fact]
    public async Task MoveAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "dest", "fldr-dest", times: int.MaxValue);
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            "{\"kind\":\"drive#file\",\"id\":\"id-src\",\"parents\":[\"fldr-src\"]}"));
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-dest", "report.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("id-sibling", "Report.txt", size: 1)])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsUpdate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-src", "report.txt")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("dest/report.txt"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("report.txt", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty();
        handler.RequestsMatching(r => r.Method == HttpMethod.Patch).Should().BeEmpty("nothing is renamed either");
    }

    /// <summary>A case-only rename of the SAME file lists the file itself as the "occupant". It is the object
    /// being moved, so it is neither refused nor cleared: Drive renames it in place and nothing is
    /// deleted.</summary>
    [Fact]
    public async Task MoveAsync_a_case_only_rename_of_the_same_file_renames_it_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "dest", "fldr-dest", times: int.MaxValue);
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            "{\"kind\":\"drive#file\",\"id\":\"id-src\",\"parents\":[\"fldr-dest\"]}"));
        handler.On(
            GoogleDriveTestClient.ListNamedIn("fldr-dest", "report.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("id-src", "Report.txt", size: 1)])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsUpdate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-src", "report.txt")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("dest/report.txt"), CancellationToken.None);

        result.Ref.Should().Be(GoogleDriveRefs.ToRef("id-src"));
        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty();
        var update = handler.RequestsMatching(r => r.Method == HttpMethod.Patch).Should().ContainSingle().Which;
        JsonDocument.Parse(update.DecodedBody).RootElement.GetProperty("name").GetString().Should().Be("report.txt");
    }

    /// <summary>The copy half of the case rule. The occupant here is the copy's own SOURCE, which a copy never
    /// excludes — before the rule, clearing it would have deleted the very file being copied.</summary>
    [Fact]
    public async Task CopyAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            GoogleDriveTestClient.FileJson("id-src", "Report.txt", modified: Modified)));
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "report.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("id-src", "Report.txt", size: 1)])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsCopy, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-copy", "report.txt")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("report.txt"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageConflictException>()).Which.Message.Should().Contain("only by case");
        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty();
        handler.RequestsMatching(r => r.Path.EndsWith("/copy", StringComparison.Ordinal)).Should().BeEmpty();
    }

    /// <summary>A copy aimed at its own source's exact name in the same folder finds the source itself as the
    /// destination's occupant. Clearing it would delete the very file being copied (a delete FS §7 never
    /// authorised), so the copy is refused with a <see cref="StorageConflictException"/> — the way OneDrive
    /// and Dropbox refuse it — and no <c>files.delete</c> and no <c>files.copy</c> goes out.</summary>
    [Fact]
    public async Task CopyAsync_onto_its_own_exact_name_in_the_same_parent_is_refused_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            GoogleDriveTestClient.FileJson("id-src", "report.txt", modified: Modified)));
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "report.txt"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("id-src", "report.txt", size: 1)])));
        handler.Always(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(GoogleDriveTestClient.IsCopy, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-copy", "report.txt")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(
            GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("report.txt"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().NotContain("report.txt", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty("the source is never cleared");
        handler.RequestsMatching(r => r.Path.EndsWith("/copy", StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public async Task CopyAsync_uses_files_copy_and_carries_the_source_mtime_over()
    {
        const string Md5 = "098f6bcd4621d373cade4e832627b4f6";

        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(GoogleDriveTestClient.IsGet, _ => Scripted.Json(
            GoogleDriveTestClient.FileJson("id-src", "src.bin", modified: Modified)));
        handler.On(GoogleDriveTestClient.ListNamedIn(RootId, "copy.bin"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));
        handler.On(GoogleDriveTestClient.IsCopy, _ => Scripted.Json(GoogleDriveTestClient.FileJson("id-copy", "copy.bin", md5: Md5)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var result = await adapter.CopyAsync(GoogleDriveRefs.ToRef("id-src"), ProviderPath.Parse("copy.bin"), CancellationToken.None);

        result.Should().Be(new TransferResult(GoogleDriveRefs.ToRef("id-copy"), Md5, "md5"));

        var copy = handler.RequestsMatching(r => r.Path.EndsWith("/copy", StringComparison.Ordinal)).Should().ContainSingle().Which;
        copy.Path.Should().EndWith("/drive/v3/files/id-src/copy");

        // Drive stamps a copy with the time it was made, so the source's modifiedTime has to be carried over
        // explicitly or the partition would quietly stop honouring PreservesMtime.
        var body = JsonDocument.Parse(copy.DecodedBody).RootElement;
        body.GetProperty("name").GetString().Should().Be("copy.bin");
        body.GetProperty("parents").EnumerateArray().Select(p => p.GetString()).Should().Equal(RootId);
        body.GetProperty("modifiedTime").GetString().Should().StartWith("2026-03-04T05:06:07");
    }

    // ---- delete -------------------------------------------------------------

    [Fact]
    public async Task DeleteAsync_sends_files_delete()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteAsync(GoogleDriveRefs.ToRef("id-file"), CancellationToken.None);

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().ContainSingle().Which
            .Path.Should().EndWith("/drive/v3/files/id-file");
    }

    [Fact]
    public async Task DeleteAsync_of_an_object_that_is_already_gone_succeeds()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsDelete, _ => Scripted.Error(HttpStatusCode.NotFound, "notFound"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteAsync(GoogleDriveRefs.ToRef("id-file"), CancellationToken.None);
    }

    // ---- folders ------------------------------------------------------------

    [Fact]
    public async Task EnsureFolderAsync_creates_the_whole_chain()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.NoFolder(RootId, "a");
        handler.On(
            request => GoogleDriveTestClient.IsCreate(request),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("fldr-a", "a", GoogleDriveLimits.FolderMime)));
        handler.NoFolder("fldr-a", "b");
        handler.On(
            request => GoogleDriveTestClient.IsCreate(request),
            _ => Scripted.Json(GoogleDriveTestClient.FileJson("fldr-b", "b", GoogleDriveLimits.FolderMime)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);

        var creates = handler.RequestsMatching(GoogleDriveTestClient.WasCreate);
        creates.Should().HaveCount(2);
        creates.Select(c => JsonDocument.Parse(c.DecodedBody).RootElement.GetProperty("name").GetString()).Should().Equal("a", "b");
        creates.Select(c => JsonDocument.Parse(c.DecodedBody).RootElement.GetProperty("mimeType").GetString())
            .Should().AllBe(GoogleDriveLimits.FolderMime);
    }

    /// <summary>ADR-0025: Drive's by-name folder lookup may match regardless of case, so asking for
    /// <c>Docs</c> can find a folder called <c>docs</c> — a DIFFERENT folder in ps-ps' tree. Resolving to it
    /// would silently merge the two, so a case-only match is a <see cref="StorageConflictException"/> and no
    /// folder is created, at that level or below.</summary>
    [Fact]
    public async Task EnsureFolderAsync_refuses_a_folder_that_exists_only_under_a_case_variant_and_creates_nothing()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "Docs"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("fldr-docs", "docs", GoogleDriveLimits.FolderMime)])));
        handler.Always(GoogleDriveTestClient.IsCreate, _ => Scripted.Json(GoogleDriveTestClient.FileJson("fldr-new", "x", GoogleDriveLimits.FolderMime)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs/sub"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("Docs", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty();
    }

    [Fact]
    public async Task EnsureFolderAsync_accepts_a_folder_that_exists_under_exactly_the_requested_spelling()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "Docs", "fldr-docs");

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs"), CancellationToken.None);

        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty();
    }

    /// <summary>Drive allows duplicate names, so a case variant and the exact spelling can both exist; the
    /// exact one is the folder asked for, whichever is older.</summary>
    [Fact]
    public async Task EnsureFolderAsync_prefers_the_exact_spelling_over_an_older_case_variant()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.On(
            GoogleDriveTestClient.ListNamedIn(RootId, "Docs"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson(
            [
                GoogleDriveTestClient.FileJson("fldr-lower", "docs", GoogleDriveLimits.FolderMime, created: Modified),
                GoogleDriveTestClient.FileJson("fldr-exact", "Docs", GoogleDriveLimits.FolderMime, created: Modified.AddDays(1)),
            ])));
        handler.On(GoogleDriveTestClient.ListNamedIn("fldr-exact", "a.txt"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs"), CancellationToken.None);
        (await adapter.StatAsync(ProviderPath.Parse("Docs/a.txt"), CancellationToken.None)).Should().BeNull("the lookup ran in the exact folder");

        handler.RequestsMatching(GoogleDriveTestClient.WasCreate).Should().BeEmpty();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_deletes_an_empty_folder_and_forgets_its_id()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "empty", "fldr-empty", times: int.MaxValue);
        handler.On(GoogleDriveTestClient.ListChildrenOf("fldr-empty"), _ => Scripted.Json(GoogleDriveTestClient.FileListJson([])));
        handler.On(GoogleDriveTestClient.IsDelete, _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("empty"), CancellationToken.None);

        var probe = handler.RequestsMatching(r => GoogleDriveTestClient.WasList(r) && r.QueryValue("q")!.StartsWith("'fldr-empty'", StringComparison.Ordinal))
            .Should().ContainSingle().Which;
        probe.QueryValue("pageSize").Should().Be("1", "one child is enough to know the folder is not empty");

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().ContainSingle().Which
            .Path.Should().EndWith("/drive/v3/files/fldr-empty");

        // The id is forgotten, so the next resolution looks it up again rather than handing out a dead one.
        var listsBefore = handler.RequestsMatching(GoogleDriveTestClient.WasList).Count;
        await adapter.StatAsync(ProviderPath.Parse("empty"), CancellationToken.None);
        handler.RequestsMatching(GoogleDriveTestClient.WasList).Count.Should().BeGreaterThan(listsBefore);
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_leaves_a_folder_that_still_has_children()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "full", "fldr-full", times: int.MaxValue);
        handler.On(
            GoogleDriveTestClient.ListChildrenOf("fldr-full"),
            _ => Scripted.Json(GoogleDriveTestClient.FileListJson([GoogleDriveTestClient.FileJson("id-child", "child.bin", size: 1)])));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("full"), CancellationToken.None);

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty();
    }

    /// <summary>Best effort, per the contract: an empty-folder cleanup never fails a caller's
    /// operation.</summary>
    [Fact]
    public async Task DeleteFolderIfEmptyAsync_swallows_a_provider_failure()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();
        handler.WithFolder(RootId, "flaky", "fldr-flaky", times: int.MaxValue);
        handler.Always(GoogleDriveTestClient.ListChildrenOf("fldr-flaky"), _ => Scripted.Error(HttpStatusCode.InternalServerError, "backendError"));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("flaky"), CancellationToken.None);
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_never_touches_the_partition_root()
    {
        var handler = new ScriptedHandler().WithToken().WithRoot();

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Root, CancellationToken.None);

        handler.RequestsMatching(GoogleDriveTestClient.WasDelete).Should().BeEmpty("the partition root outlives the objects in it");
    }

    // ---- quota and health ---------------------------------------------------

    [Fact]
    public async Task GetQuotaAsync_maps_limit_and_usage()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsAbout, _ => Scripted.Json(GoogleDriveTestClient.AboutJson(15L << 30, 3L << 30)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(15L << 30, 3L << 30));
    }

    /// <summary>An unlimited account reports no <c>limit</c> at all; null means "unknown", which is what the
    /// placement engine needs to hear.</summary>
    [Fact]
    public async Task GetQuotaAsync_reports_an_unlimited_account_as_unknown_capacity()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsAbout, _ => Scripted.Json(GoogleDriveTestClient.AboutJson(null, 3L << 30)));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(null, 3L << 30));
    }

    /// <summary>One <c>about.get</c> proves the refresh token, the OAuth client and Drive's availability, and
    /// brings the quota back with it.</summary>
    [Fact]
    public async Task CheckHealthAsync_reports_ok_with_the_quota()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(GoogleDriveTestClient.IsAbout, _ => Scripted.Json(GoogleDriveTestClient.AboutJson(15L << 30, 3L << 30, "someone@example.com")));

        await using var adapter = GoogleDriveTestClient.Adapter(handler);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Ok.Should().BeTrue();
        health.Error.Should().BeNull();
        health.Quota.Should().Be(new QuotaInfo(15L << 30, 3L << 30));

        handler.RequestsMatching(r => r.Path.EndsWith("/drive/v3/about", StringComparison.Ordinal))
            .Should().ContainSingle().Which.QueryValue("fields").Should().Be("storageQuota,user");
    }

    /// <summary>A REFUSED CREDENTIAL is thrown, not reported. <c>HealthService</c> records a returned
    /// <c>HealthResult(Ok: false)</c> with <c>authFailure: false</c> and needs three consecutive failures to
    /// mark the partition unreachable; only a thrown <see cref="StorageAuthException"/> sets
    /// <c>authFailure: true</c> and flips it on the first failed sweep. A revoked or expired grant is exactly
    /// that — no later sample can fix it and the user must re-authorise — which is what FS §20 scenario 11
    /// promises. Flattening it into a report would make a revoked Drive grant take three sweeps and read as a
    /// plain outage.
    ///
    /// <para>Still one sample, not a ladder, and still without the access token in the message.</para></summary>
    [Fact]
    public async Task CheckHealthAsync_throws_a_refused_credential_without_retrying_and_without_the_token()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            GoogleDriveTestClient.IsAbout,
            _ => Scripted.Error(HttpStatusCode.Unauthorized, "authError", $"Invalid Credentials for Bearer {GoogleDriveTestClient.AccessToken}"));

        // Six attempts would be spent if health were retried like anything else.
        var resilience = GoogleDriveTestClient.NoResilience with { MaxAttempts = 6, BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero };
        await using var adapter = GoogleDriveTestClient.Adapter(handler, resilience);

        var act = async () => await adapter.CheckHealthAsync(CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageAuthException>()).Which;
        thrown.Message.Should().Contain("authError");
        thrown.Message.Should().NotContain(GoogleDriveTestClient.AccessToken);
        thrown.ProviderMessage.Should().NotContain(GoogleDriveTestClient.AccessToken);

        handler.RequestsMatching(r => r.Path.EndsWith("/drive/v3/about", StringComparison.Ordinal))
            .Should().ContainSingle("a health probe is one sample, not a ladder");
    }

    /// <summary>Every other failure stays a report: the credential is fine and the provider may well be back
    /// next sample, so a 503 counts once towards the three-strikes breaker rather than flipping the partition
    /// on its own. Still one sample — the probe never spends a retry ladder.</summary>
    [Fact]
    public async Task CheckHealthAsync_reports_an_outage_without_retrying()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            GoogleDriveTestClient.IsAbout,
            _ => Scripted.Error(HttpStatusCode.ServiceUnavailable, "backendError", "the backend is unavailable"));

        var resilience = GoogleDriveTestClient.NoResilience with { MaxAttempts = 6, BaseDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero };
        await using var adapter = GoogleDriveTestClient.Adapter(handler, resilience);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Ok.Should().BeFalse();
        health.Quota.Should().BeNull();
        health.Error.Should().NotBeNullOrEmpty();
        health.Error.Should().Contain("backendError");

        handler.RequestsMatching(r => r.Path.EndsWith("/drive/v3/about", StringComparison.Ordinal))
            .Should().ContainSingle("a health probe is one sample, not a ladder");
    }

    /// <summary>Tracks whether the response's content — and so the connection under it — was released.</summary>
    private sealed class DisposeTrackingContent(byte[] payload) : ByteArrayContent(payload)
    {
        public bool Disposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    /// <summary>A response body that cannot be opened at all: the connection died between the headers and
    /// the first byte.</summary>
    private sealed class FaultingContent : HttpContent
    {
        public bool Disposed { get; private set; }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new IOException("the connection dropped before the body arrived.");

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}

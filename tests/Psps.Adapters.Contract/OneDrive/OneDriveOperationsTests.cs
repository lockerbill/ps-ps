using System.Net;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.OneDrive;

/// <summary>Every non-resumable contract method against a scripted Microsoft Graph (DS §7.4). What is
/// asserted is the WIRE: the URL, the query, the headers and the body that went out, because that is the
/// only part of an adapter a live account can disagree with.</summary>
public sealed class OneDriveOperationsTests
{
    private const string ItemId = "01ABCDEF!123";

    /// <summary>A real retry ladder for the two facts that are ABOUT retrying. Every other fact in this file
    /// runs on <c>NoResilience</c>, because what it is testing is not the pipeline.</summary>
    private static readonly OneDriveResilienceOptions Ladder = OneDriveTestClient.NoResilience with
    {
        MaxAttempts = 3,
        BaseDelay = TimeSpan.FromMilliseconds(10),
        MaxDelay = TimeSpan.FromMilliseconds(50),
    };

    // ---- CreateAsync: the drive probe ---------------------------------------

    /// <summary>A capability is a promise about every object on the partition, and which hash Graph fills
    /// depends on the DRIVE: business and document-library drives report <c>quickXorHash</c>, personal ones
    /// <c>sha256Hash</c>. So the factory resolves the drive once, before the adapter exists.</summary>
    [Theory]
    [InlineData("business", AdapterCapabilities.ProviderQuickXor)]
    [InlineData("documentLibrary", AdapterCapabilities.ProviderQuickXor)]
    [InlineData("personal", AdapterCapabilities.ProviderSha256)]
    public async Task CreateAsync_probes_the_drive_and_takes_its_hash_kind_from_the_drive_type(string driveType, AdapterCapabilities expected)
    {
        var handler = new ScriptedHandler().WithToken().WithDrive(driveType);

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(), CancellationToken.None);

        adapter.Capabilities.Should().HaveFlag(expected);
        adapter.Capabilities.Should().NotHaveFlag(
            expected == AdapterCapabilities.ProviderQuickXor ? AdapterCapabilities.ProviderSha256 : AdapterCapabilities.ProviderQuickXor);

        var probes = handler.RequestsMatching(request => request.Path.EndsWith("/me/drive", StringComparison.Ordinal));
        probes.Should().ContainSingle();
        probes[0].QueryValue("$select").Should().Be("id,driveType,quota,owner");
    }

    /// <summary>The rest of the capability set is exactly what DS §7.4 says, and nothing inferred. No
    /// <c>CaseSensitive</c> — OneDrive matches names case-insensitively, so Core applies the sibling guard
    /// (DS §7.5) — and no <c>UnorderedParts</c>.</summary>
    [Fact]
    public async Task The_capability_set_is_the_one_the_spec_names()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive("business");

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(), CancellationToken.None);

        adapter.Capabilities.Should().Be(
            AdapterCapabilities.ServerSideMove
            | AdapterCapabilities.ServerSideCopy
            | AdapterCapabilities.ReportsQuota
            | AdapterCapabilities.RangeRead
            | AdapterCapabilities.PreservesMtime
            | AdapterCapabilities.RequiresUploadLength
            | AdapterCapabilities.ProviderQuickXor);
    }

    /// <summary>A config that already names both the drive and its type has told the factory everything the
    /// probe would have learnt, so the probe is skipped: one fewer Graph call per adapter build, on every
    /// rebuild of every partition.</summary>
    [Fact]
    public async Task CreateAsync_skips_the_probe_when_the_config_names_the_drive_and_its_type()
    {
        var handler = new ScriptedHandler().WithToken();

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition("b!some-drive", "personal"), CancellationToken.None);

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.ProviderSha256);
        handler.GraphRequests().Should().BeEmpty("nothing was left to ask");
    }

    [Fact]
    public async Task CreateAsync_still_probes_when_only_the_drive_id_is_known()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive("business");

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition("b!some-drive"), CancellationToken.None);

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.ProviderQuickXor);
        OneDriveTestClient.Decoded(handler.GraphRequests().Should().ContainSingle().Which.Uri)
            .Should().EndWith("/drives/b!some-drive");
    }

    /// <summary>A drive that cannot be read fails the BUILD, not the first operation: a partition whose
    /// credentials are refused must never reach placement pretending to know which hash it speaks.</summary>
    [Fact]
    public async Task CreateAsync_fails_when_the_probe_is_refused()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "unauthenticated"));

        var act = async () => await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    /// <summary>The factory's drive probe runs before any adapter exists, on its own pipeline, and reads a
    /// failure body under the same cap the adapter will use (<see cref="OneDriveResilienceOptions.Default"/>):
    /// a 10 MiB answer is read only up to it, and Graph's message, which closes well inside it, is still
    /// read.</summary>
    [Fact]
    public async Task The_drive_probe_reads_at_most_the_configured_error_cap()
    {
        var cap = OneDriveResilienceOptions.Default.EffectiveMaxErrorBodyBytes;
        var json = "{\"error\":{\"code\":\"invalidRequest\",\"message\":\"refused\"}}";
        var padded = json + new string(' ', (10 * 1024 * 1024) - json.Length);
        var counting = new CountingStream(new MemoryStream(Encoding.UTF8.GetBytes(padded)));

        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsDrive, _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StreamContent(counting) });

        var act = async () => await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.ProviderMessage.Should().Be("refused");
        counting.BytesRead.Should().BeLessThanOrEqualTo(
            cap + 128 * 1024,
            "at most the cap, plus at most one read-buffer's worth the reader had already asked for");
    }

    // ---- StatAsync ----------------------------------------------------------

    [Fact]
    public async Task StatAsync_maps_every_field_it_asked_for()
    {
        var modified = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.Zero);
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a/b.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(
                ItemId, "b.txt", size: 4096, lastModified: modified.AddDays(-1), fileSystemModified: modified,
                quickXor: "QUICKXOR==", eTag: "\"{GUID},3\"")));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("a/b.txt"), CancellationToken.None);

        info.Should().NotBeNull();
        info!.Path.Value.Should().Be("a/b.txt");
        info.Ref.Should().Be(OneDriveRefs.ToRef(ItemId));
        info.IsFolder.Should().BeFalse();
        info.Size.Should().Be(4096);
        info.Modified.Should().Be(modified, "fileSystemInfo.lastModifiedDateTime is the time ps-ps set");
        info.ProviderHash.Should().Be("QUICKXOR==");
        info.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        info.ETag.Should().Be("\"{GUID},3\"");
        info.Md5.Should().BeNull("Graph reports no MD5");

        var stat = handler.GraphRequests().Single(r => r.Method == HttpMethod.Get);
        OneDriveTestClient.Decoded(stat.Uri).Should().Be("/v1.0/me/drive/root:/ps-ps/a/b.txt");
        stat.QueryValue("$select").Should().Be("id,name,size,lastModifiedDateTime,fileSystemInfo,file,folder,eTag");
    }

    /// <summary>DS §5: an adapter without <c>CaseSensitive</c> reports the PROVIDER's spelling of the name,
    /// not the caller's — that is the only thing <c>UploadPreparer</c>'s case-only-sibling guard has to
    /// compare against.</summary>
    [Fact]
    public async Task StatAsync_reports_the_providers_own_spelling()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a/README.TXT"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "ReadMe.txt", size: 1)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("a/README.TXT"), CancellationToken.None);

        info!.Path.Value.Should().Be("a/ReadMe.txt");
    }

    /// <summary>ADR-0015: a provider spelling becomes a <see cref="ProviderPath"/> only in NFC. macOS
    /// clients hand Graph decomposed names, and an ordinal comparison against a composed one would call two
    /// spellings of the same name different.</summary>
    [Fact]
    public async Task StatAsync_normalises_the_providers_spelling_to_nfc()
    {
        const string Decomposed = "cafe\u0301.txt";   // "cafe" + combining acute
        const string Composed = "caf\u00e9.txt";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Get, "/root:/ps-ps/"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, Decomposed, size: 1)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse(Composed), CancellationToken.None);

        info!.Path.Value.Should().Be(Composed);
    }

    [Fact]
    public async Task StatAsync_of_a_folder_reports_it_as_one()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("fldr", "a", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("a"), CancellationToken.None);

        info!.IsFolder.Should().BeTrue();
        info.Size.Should().Be(0);
        info.ProviderHash.Should().BeNull();
    }

    [Fact]
    public async Task StatAsync_of_a_missing_object_is_null_rather_than_a_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/gone.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        (await adapter.StatAsync(ProviderPath.Parse("gone.txt"), CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task StatAsync_of_a_personal_drive_reports_the_sha256_as_the_provider_hash()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a.bin"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "a.bin", size: 2, sha1: "AAAA", sha256: "BBBB")));

        await using var adapter = OneDriveTestClient.Adapter(handler, driveType: "personal");

        var info = await adapter.StatAsync(ProviderPath.Parse("a.bin"), CancellationToken.None);

        info!.ProviderHash.Should().Be("BBBB");
        info.ProviderHashKind.Should().Be(ProviderHashKinds.Sha256);
        info.Sha256.Should().Be("BBBB");
    }

    // ---- PutAsync -----------------------------------------------------------

    [Fact]
    public async Task PutAsync_sends_one_simple_put_whose_body_is_the_content()
    {
        var payload = RandomNumberGenerator.GetBytes(1 << 20);
        var quickXor = QuickXorOf(payload);
        var source = new EofRecordingStream(payload);

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/a/big.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "big.bin", size: payload.Length, quickXor: quickXor, eTag: "\"e1\"")));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("a/big.bin"), source, payload.Length, new PutOptions(ContentType: "application/x-thing"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef(ItemId));
        result.Size.Should().Be(payload.Length);
        result.ProviderHash.Should().Be(quickXor);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.QuickXor);
        result.ETag.Should().Be("\"e1\"");
        source.ReadToEof.Should().BeTrue("Core's hashing stream finalises the blob hash on the zero-length read");

        var put = handler.GraphRequests().Should().ContainSingle().Which;
        put.Method.Should().Be(HttpMethod.Put);
        OneDriveTestClient.Decoded(put.Uri).Should().Be("/v1.0/me/drive/root:/ps-ps/a/big.bin:/content");
        put.QueryValue("@microsoft.graph.conflictBehavior").Should().Be("replace");
        put.ContentType.Should().StartWith("application/x-thing");
        put.Body.Should().Equal(payload, "the media body is byte-for-byte the caller's content");
    }

    /// <summary>A personal drive speaks SHA-256, and the in-flight hash has to be of THAT kind for the
    /// cross-check to mean anything (ADR-0016).</summary>
    [Fact]
    public async Task PutAsync_on_a_personal_drive_checks_the_sha256()
    {
        var payload = Encoding.UTF8.GetBytes("personal drives report sha256Hash");
        var sha256 = Convert.ToHexString(SHA256.HashData(payload));

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/p.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "p.bin", size: payload.Length, sha256: sha256)));

        await using var adapter = OneDriveTestClient.Adapter(handler, driveType: "personal");

        var result = await adapter.PutAsync(
            ProviderPath.Parse("p.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        result.ProviderHash.Should().Be(sha256);
        result.ProviderHashKind.Should().Be(ProviderHashKinds.Sha256);
        result.Sha256.Should().Be(sha256);
    }

    /// <summary>A hash that does not match what went up means the stored object is not the blob ps-ps
    /// thinks it is, and recording it would poison every later scrub.</summary>
    [Fact]
    public async Task PutAsync_refuses_a_hash_that_disagrees_with_the_content()
    {
        var payload = Encoding.UTF8.GetBytes("some content");

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/x.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "x.bin", size: payload.Length, quickXor: "bm90IHRoZSByaWdodCBoYXNo")));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("x.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("does not match");
    }

    /// <summary>A drive that reported no hash at all is not a failure: the object is there, and ADR-0016
    /// says set the kind only when there is a value to go with it.</summary>
    [Fact]
    public async Task PutAsync_without_a_reported_hash_reports_no_kind_either()
    {
        var payload = Encoding.UTF8.GetBytes("still a good object");

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/y.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "y.bin", size: payload.Length)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("y.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        result.ProviderHash.Should().BeNull();
        result.ProviderHashKind.Should().BeNull();
    }

    /// <summary>Graph's simple upload carries no metadata, so the one thing OneDrive owns and ps-ps promises
    /// — <c>PreservesMtime</c> — is set by a following PATCH. Only when the caller named an mtime.</summary>
    [Fact]
    public async Task PutAsync_stamps_the_mtime_the_caller_named()
    {
        var payload = Encoding.UTF8.GetBytes("timed");
        var mtime = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/t.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "t.bin", size: payload.Length)));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "t.bin", size: payload.Length, fileSystemModified: mtime, eTag: "\"e2\"")));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.PutAsync(
            ProviderPath.Parse("t.bin"), new MemoryStream(payload), payload.Length, new PutOptions(Mtime: mtime), CancellationToken.None);

        result.ETag.Should().Be("\"e2\"", "the PATCH's own answer is the object's current state");

        var patch = handler.GraphRequests().Single(r => r.Method == HttpMethod.Patch);
        OneDriveTestClient.Json(patch.Body).GetProperty("fileSystemInfo").GetProperty("lastModifiedDateTime")
            .GetString().Should().Be(OneDriveTestClient.Rfc3339(mtime));
    }

    [Fact]
    public async Task PutAsync_without_an_mtime_sends_no_patch()
    {
        var payload = Encoding.UTF8.GetBytes("untimed");

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/u.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "u.bin", size: payload.Length)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.PutAsync(ProviderPath.Parse("u.bin"), new MemoryStream(payload), payload.Length, new PutOptions(), CancellationToken.None);

        handler.GraphRequests().Should().ContainSingle();
    }

    /// <summary>A content-stream fault is the CALLER's error — an upstream client that hung up — not a
    /// provider failure, so it travels back unchanged rather than dressed as a
    /// <see cref="StorageException"/>.</summary>
    [Fact]
    public async Task PutAsync_propagates_a_faulted_content_stream_unchanged()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/f.bin:/content"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "f.bin", size: 10)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("f.bin"), new ThrowingStream(), 10, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<ThrowingStreamException>();
    }


    // ---- the 401 replay -----------------------------------------------------

    /// <summary>Graph can refuse a token this process still considers valid — a revoked session, a rotated
    /// key, a clock skew. For a request with NO body the client answers that once: it invalidates the cached
    /// access token, mints a fresh one and replays.</summary>
    [Fact]
    public async Task A_401_on_a_bodyless_request_mints_a_fresh_token_and_replays_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a.bin"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "invalidAuthenticationToken"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a.bin"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "a.bin", size: 5)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var info = await adapter.StatAsync(ProviderPath.Parse("a.bin"), CancellationToken.None);

        info!.Size.Should().Be(5);
        handler.GraphRequests().Should().HaveCount(2, "the refused request is replayed exactly once");
        TokenRequests(handler).Should().Be(2, "the cached token was invalidated, so the replay carries a fresh one");
    }

    /// <summary>A second <c>401</c> is a real credential problem, not a stale token, so it is not replayed
    /// again — a loop would spend the refresh token on it.</summary>
    [Fact]
    public async Task A_401_that_survives_the_replay_is_an_auth_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a.bin"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "unauthenticated"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("a.bin"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
        handler.GraphRequests().Should().HaveCount(2, "one attempt and one replay, and no more");
    }

    /// <summary>The dangerous half of the same rule, and the reason <c>replayable: false</c> at the put site
    /// is not a bare bool: a request carrying the caller's forward-only stream has already SPENT it, so a
    /// replay would send a truncated body that Graph would store without complaint. It is sent exactly once
    /// and the failure goes back to the caller (FS §6.2).</summary>
    [Fact]
    public async Task A_401_on_a_request_carrying_a_body_is_never_replayed()
    {
        var payload = Encoding.UTF8.GetBytes("a body a replay would have spent");
        var source = new EofRecordingStream(payload);

        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Put, "/root:/ps-ps/b.bin:/content"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "invalidAuthenticationToken"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("b.bin"), source, payload.Length, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Put, "/root:/ps-ps/b.bin:/content"))
            .Should().ContainSingle("a replay would send a stream that has already been read to its end");
    }

    // ---- OpenReadAsync ------------------------------------------------------

    /// <summary>Graph answers <c>GET …/content</c> with a <c>302</c> to a pre-authenticated URL that REFUSES
    /// an <c>Authorization</c> header, so the redirect is followed by hand: same <c>Range</c>, no bearer
    /// token.</summary>
    [Fact]
    public async Task OpenReadAsync_follows_the_redirect_with_the_range_and_without_the_token()
    {
        const string Download = "https://my.sharepoint.example/download/abc?token=pre-authenticated";
        var payload = Encoding.UTF8.GetBytes("0123456789");

        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"), _ => OneDriveTestClient.Redirect(Download));
        handler.On(
            request => request.RequestUri?.ToString() == Download,
            _ => Scripted.Bytes(payload, HttpStatusCode.PartialContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await using (var stream = await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), new ByteRange(10, 19), CancellationToken.None))
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, CancellationToken.None);
            buffer.ToArray().Should().Equal(payload);
        }

        var content = handler.Requests.Single(r => r.Path.EndsWith("/content", StringComparison.Ordinal));
        content.Header("Range").Should().Be("bytes=10-19");
        content.Header("Authorization").Should().StartWith("Bearer ");

        var followed = handler.Requests.Single(r => r.Uri.ToString() == Download);
        followed.Header("Range").Should().Be("bytes=10-19", "the redirect must carry the range the caller asked for");
        followed.Header("Authorization").Should().BeNull("a pre-authenticated URL refuses a bearer token");
    }

    /// <summary>Both responses hold a connection, and a caller doing the obvious
    /// <c>await using</c> must release both or the handler's pool stalls after a few reads.</summary>
    [Fact]
    public async Task OpenReadAsync_releases_both_responses_when_the_stream_is_disposed()
    {
        const string Download = "https://my.sharepoint.example/download/def";
        var redirect = OneDriveTestClient.Redirect(Download);
        var final = Scripted.Bytes(Encoding.UTF8.GetBytes("payload"));

        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"), _ => redirect);
        handler.On(request => request.RequestUri?.ToString() == Download, _ => final);

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var stream = await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), null, CancellationToken.None);
        await stream.DisposeAsync();

        var disposed = () => redirect.Content.ReadAsStringAsync(CancellationToken.None);
        var disposedFinal = () => final.Content.ReadAsStringAsync(CancellationToken.None);
        await disposed.Should().ThrowAsync<ObjectDisposedException>();
        await disposedFinal.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task OpenReadAsync_without_a_redirect_reads_the_body_directly()
    {
        var payload = Encoding.UTF8.GetBytes("straight through");

        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"), _ => Scripted.Bytes(payload));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await using var stream = await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), null, CancellationToken.None);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, CancellationToken.None);

        buffer.ToArray().Should().Equal(payload);
    }

    [Fact]
    public async Task OpenReadAsync_of_a_missing_object_is_a_not_found()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, $"/items/{ItemId}/content"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.OpenReadAsync(OneDriveRefs.ToRef(ItemId), null, CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotFoundException>();
    }

    // ---- MoveAsync ----------------------------------------------------------

    [Fact]
    public async Task MoveAsync_patches_the_parent_and_the_name()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("moved-id", "to.txt", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef("moved-id"));
        result.ProviderHash.Should().BeNull("a move preserves the object, so the caller keeps the hash it had");
        result.ProviderHashKind.Should().BeNull();

        var patch = handler.GraphRequests().Should().ContainSingle().Which;
        var body = OneDriveTestClient.Json(patch.Body);
        body.GetProperty("name").GetString().Should().Be("to.txt");
        body.GetProperty("parentReference").GetProperty("path").GetString().Should().Be("/drive/root:/ps-ps/dest");
        body.GetProperty("@microsoft.graph.conflictBehavior").GetString().Should().Be(
            "fail",
            "Graph matches names case-insensitively, so a server-side replace could overwrite a sibling differing only by case; every overwrite goes through the adapter's own clearing");
    }

    /// <summary>ADR-0021 authorises clearing the destination NAME. A file carrying it is what the caller
    /// asked to replace, so it goes and the PATCH is tried once more.</summary>
    [Fact]
    public async Task MoveAsync_clears_a_file_occupying_the_destination_and_retries_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "to.txt", size: 3)));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/occupant"), _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "to.txt", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef(ItemId));
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Patch, $"/items/{ItemId}")).Should().HaveCount(2);
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Delete, "/items/occupant")).Should().ContainSingle();
    }

    /// <summary>A FOLDER carrying the destination name is never cleared: deleting it would take its whole
    /// subtree, which is far beyond the name collision ADR-0021 authorises. The move is refused and nothing
    /// is deleted at all — and the refusal names neither the path nor a token, because it travels out to the
    /// API surface.</summary>
    [Fact]
    public async Task MoveAsync_refuses_a_folder_occupying_the_destination_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "to.txt", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageException>()).Which;
        thrown.Message.Should().Contain("folder");
        thrown.Message.Should().NotContain("dest/to.txt");
        thrown.Message.Should().NotContain(OneDriveTestClient.AccessToken);
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Patch, $"/items/{ItemId}")).Should()
            .ContainSingle("the second PATCH is never attempted");
    }

    [Fact]
    public async Task MoveAsync_onto_a_name_nothing_holds_surfaces_the_conflict()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
    }

    /// <summary>Graph resolves <c>dest/report.txt</c> to a DIFFERENT live file called <c>Report.txt</c>. That
    /// is not the name the caller asked to replace — ps-ps' own tree holds them as two objects — so the move
    /// is refused as a conflict and nothing is deleted (FS §7, ADR-0021).</summary>
    [Fact]
    public async Task MoveAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/report.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("sibling", "Report.txt", size: 3)));
        handler.Always(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/sibling"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/report.txt"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("report.txt", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Patch, $"/items/{ItemId}")).Should()
            .ContainSingle("the second PATCH is never attempted");
    }

    /// <summary>The retry trap: a PATCH whose success was lost in transit is retried, and the retry may find
    /// the name held by the very item that was just moved there. That occupant is the caller's own file; the
    /// move already happened and is reported as done.</summary>
    [Fact]
    public async Task MoveAsync_that_finds_the_moved_item_itself_at_the_destination_is_done_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "to.txt", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef(ItemId));
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty("the occupant IS the moved item");
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Patch, $"/items/{ItemId}")).Should().ContainSingle();
    }

    /// <summary>The same trap on the SECOND attempt: the occupant is cleared, the retried PATCH lands but its
    /// answer is lost, and the next conflict finds the moved item itself at the name. That is success, and
    /// the name is cleared only once.</summary>
    [Fact]
    public async Task MoveAsync_whose_retry_after_clearing_meets_the_moved_item_is_still_a_success()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "to.txt", size: 3)));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/occupant"), _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "to.txt", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef(ItemId));
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().ContainSingle("the name is cleared at most once");
    }

    /// <summary>A second conflict after clearing, with somebody ELSE's file now at the name, surfaces: there
    /// is never a second clearing.</summary>
    [Fact]
    public async Task MoveAsync_never_clears_the_destination_twice()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "to.txt", size: 3)));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/occupant"), _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/to.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("someone-else", "to.txt", size: 1)));
        handler.Always(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/someone-else"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/to.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().ContainSingle()
            .Which.Path.Should().EndWith("/items/occupant");
    }

    /// <summary>A case-only rename of an item (<c>Report.txt</c> to <c>report.txt</c>) that Graph answers
    /// with <c>nameAlreadyExists</c> finds the item ITSELF at the destination, still spelled the old way. The
    /// rename did not happen, and the only object at the name is the caller's own: it is refused as a
    /// conflict, and nothing is deleted.</summary>
    [Fact]
    public async Task MoveAsync_a_refused_case_only_rename_of_the_same_item_is_a_conflict_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Patch, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/report.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson(ItemId, "Report.txt", size: 7)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.MoveAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/report.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageConflictException>();
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
    }

    // ---- CopyAsync ----------------------------------------------------------

    /// <summary>Graph's copy is asynchronous: <c>202</c> and a monitor URL, polled until it says
    /// <c>completed</c> and names the new item.</summary>
    [Fact]
    public async Task CopyAsync_polls_the_monitor_until_it_completes()
    {
        const string Monitor = "https://monitor.example/copy/1";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.On(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"inProgress\",\"percentageComplete\":40}"));
        handler.On(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"completed\",\"resourceId\":\"new-id\"}"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef("new-id"));
        result.ProviderHash.Should().BeNull();

        var post = handler.GraphRequests().Single(r => r.Method == HttpMethod.Post);
        var body = OneDriveTestClient.Json(post.Body);
        body.GetProperty("name").GetString().Should().Be("copy.txt");
        body.GetProperty("parentReference").GetProperty("path").GetString().Should().Be("/drive/root:/ps-ps/dest");
        body.GetProperty("@microsoft.graph.conflictBehavior").GetString().Should().Be(
            "fail",
            "an occupied destination is the adapter's own clearing to judge, never a server-side overwrite");

        var polls = handler.RequestsMatching(r => r.Uri.ToString() == Monitor);
        polls.Should().HaveCount(2);
        polls.Should().AllSatisfy(poll => poll.Header("Authorization").Should().BeNull("the monitor URL is pre-authenticated"));
    }

    [Fact]
    public async Task CopyAsync_throws_when_the_monitor_reports_a_failure()
    {
        const string Monitor = "https://monitor.example/copy/2";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.Always(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"failed\",\"errorCode\":\"nameAlreadyExists\"}"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("copy object");
    }

    /// <summary>A copy that never finishes is an outage, not a success: the caller has to be told rather
    /// than handed a ref to an item that may not exist.</summary>
    [Fact]
    public async Task CopyAsync_gives_up_when_the_poll_budget_runs_out()
    {
        const string Monitor = "https://monitor.example/copy/3";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.Always(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"inProgress\"}"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.Requests.Count(r => r.Uri.ToString() == Monitor).Should().Be(OneDriveTestClient.FastLimits.CopyPollAttempts);
    }

    /// <summary>A poll that failed with <c>Retry-After</c> waits exactly that long before the next one,
    /// instead of the limits' own <c>CopyPollInterval</c> (here zero) — Graph's own number beats a guess, the
    /// same rule the retry ladder already follows (DS §7.4). Waited on the injected clock (recorded, not
    /// slept through), and only for the ONE iteration after the failure: the ordinary cadence resumes once a
    /// poll succeeds.</summary>
    [Fact]
    public async Task CopyAsync_waits_the_monitors_retry_after_instead_of_the_poll_interval()
    {
        const string Monitor = "https://monitor.example/copy/5";
        var time = new RecordingTimeProvider();

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.On(
            request => request.RequestUri?.ToString() == Monitor,
            _ => OneDriveTestClient.GraphError(HttpStatusCode.TooManyRequests, "activityLimitReached", retryAfterSeconds: 7));
        handler.On(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"completed\",\"resourceId\":\"new-id\"}"));

        // MaxDelay well above the 7 s Retry-After: this fact is about preferring the monitor's own number
        // over CopyPollInterval, not about the ceiling — that is the next fact below.
        var resilience = OneDriveTestClient.NoResilience with { MaxDelay = TimeSpan.FromSeconds(60) };
        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: resilience, timeProvider: time);

        var result = await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef("new-id"));
        time.Delays.Should().ContainSingle().Which.Should().Be(TimeSpan.FromSeconds(7), "the monitor's own Retry-After, not CopyPollInterval");
    }

    /// <summary>The monitor's own <c>Retry-After</c> beats a guess, but a provider — or a proxy in front of
    /// one — asking for an hour must not hold this poll loop for an hour: clamped at the SAME
    /// <c>MaxDelay</c> ceiling the retry ladder's own delay generator already uses (DS §7.4). Fake time, so
    /// the fact does not itself wait out whatever it asserts was clamped away.</summary>
    [Fact]
    public async Task CopyAsync_clamps_the_monitors_retry_after_to_MaxDelay()
    {
        const string Monitor = "https://monitor.example/copy/6";
        var time = new RecordingTimeProvider();
        var resilience = OneDriveTestClient.NoResilience with { MaxDelay = TimeSpan.FromSeconds(60) };

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.On(
            request => request.RequestUri?.ToString() == Monitor,
            _ => OneDriveTestClient.GraphError(HttpStatusCode.TooManyRequests, "activityLimitReached", retryAfterSeconds: 3600));
        handler.On(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"completed\",\"resourceId\":\"new-id\"}"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: resilience, timeProvider: time);

        var result = await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef("new-id"));
        time.Delays.Should().ContainSingle().Which.Should().Be(resilience.MaxDelay, "an hour is clamped to the ladder's own ceiling");
    }

    [Fact]
    public async Task CopyAsync_clears_a_file_occupying_the_destination_before_it_copies()
    {
        const string Monitor = "https://monitor.example/copy/4";

        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "copy.txt", size: 3)));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/occupant"), _ => Scripted.Empty(HttpStatusCode.NoContent));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Post, $"/items/{ItemId}/copy"), _ => OneDriveTestClient.CopyAccepted(Monitor));
        handler.Always(request => request.RequestUri?.ToString() == Monitor, _ => Scripted.Json("{\"status\":\"completed\",\"resourceId\":\"new-id\"}"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var result = await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        result.Ref.Should().Be(OneDriveRefs.ToRef("new-id"));
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Delete, "/items/occupant")).Should().ContainSingle();
    }

    [Fact]
    public async Task CopyAsync_refuses_a_folder_at_the_destination_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/copy.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("occupant", "copy.txt", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/copy.txt"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("folder");
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
        handler.GraphRequests().Where(request => request.Method == HttpMethod.Post).Should()
            .BeEmpty("nothing is copied onto a folder");
    }

    /// <summary>The copy half of the case rule: a different live file whose name differs only by case is
    /// not the name the caller asked to replace, so the copy is refused and nothing is deleted.</summary>
    [Fact]
    public async Task CopyAsync_refuses_an_occupant_differing_only_by_case_and_deletes_nothing()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/dest/report.txt"),
            _ => Scripted.Json(OneDriveTestClient.ItemJson("sibling", "Report.txt", size: 3)));
        handler.Always(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/items/sibling"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CopyAsync(OneDriveRefs.ToRef(ItemId), ProviderPath.Parse("dest/report.txt"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageConflictException>()).Which.Message.Should().Contain("only by case");
        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
        handler.GraphRequests().Where(request => request.Method == HttpMethod.Post).Should().BeEmpty("nothing is copied");
    }

    // ---- DeleteAsync --------------------------------------------------------

    [Fact]
    public async Task DeleteAsync_removes_the_item()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, $"/items/{ItemId}"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteAsync(OneDriveRefs.ToRef(ItemId), CancellationToken.None);

        handler.GraphRequests().Should().ContainSingle().Which.Method.Should().Be(HttpMethod.Delete);
    }

    [Fact]
    public async Task DeleteAsync_of_something_already_gone_is_a_success()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Delete, $"/items/{ItemId}"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.NotFound, "itemNotFound"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteAsync(OneDriveRefs.ToRef(ItemId), CancellationToken.None);
    }

    // ---- folders ------------------------------------------------------------

    [Fact]
    public async Task EnsureFolderAsync_creates_every_missing_level()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            request => Scripted.Json(OneDriveTestClient.ItemJson("fldr", NameOf(request), folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);

        var creates = handler.GraphRequests().Select(r => OneDriveTestClient.Decoded(r.Uri)).ToList();
        creates.Should().Equal(
            "/v1.0/me/drive/root/children",
            "/v1.0/me/drive/root:/ps-ps:/children",
            "/v1.0/me/drive/root:/ps-ps/a:/children");

        var first = OneDriveTestClient.Json(handler.GraphRequests()[0].Body);
        first.GetProperty("name").GetString().Should().Be("ps-ps");
        first.GetProperty("folder").ValueKind.Should().Be(System.Text.Json.JsonValueKind.Object);
        first.GetProperty("@microsoft.graph.conflictBehavior").GetString().Should().Be("fail");
    }

    /// <summary>Graph itself serialises the race, so a folder somebody else created between the check and
    /// the create is a SUCCESS, not a conflict — that is what <c>mkdir -p</c> means.</summary>
    [Fact]
    public async Task EnsureFolderAsync_treats_an_existing_name_as_success()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a"), _ => Scripted.Json(OneDriveTestClient.ItemJson("fldr-a", "a", folder: true)));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a/b"), _ => Scripted.Json(OneDriveTestClient.ItemJson("fldr-b", "b", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);
    }

    /// <summary>ADR-0025: Graph matches names case-insensitively, so <c>nameAlreadyExists</c> for <c>Docs</c>
    /// may mean a folder called <c>docs</c> — a DIFFERENT folder in ps-ps' tree. Treating that as success
    /// would silently merge <c>/Docs</c> into <c>/docs</c>, so the existing folder's own spelling is read back
    /// and compared ordinally (NFC): a case-only match is a <see cref="StorageConflictException"/>, and nothing
    /// below it is created.</summary>
    [Fact]
    public async Task EnsureFolderAsync_refuses_a_folder_that_exists_only_under_a_case_variant_and_creates_nothing_below_it()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/Docs"), _ => Scripted.Json(OneDriveTestClient.ItemJson("fldr-docs", "docs", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs/sub"), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<StorageConflictException>()).Which;
        thrown.Message.Should().Contain("only by case");
        thrown.Message.Should().NotContain("Docs", "a refusal names the conflict, not the user's path");
        handler.RequestsMatching(OneDriveTestClient.WasGraphContaining(HttpMethod.Post, "/root:/ps-ps/Docs:/children"))
            .Should().BeEmpty("nothing is created under the refused level");
    }

    [Fact]
    public async Task EnsureFolderAsync_accepts_a_folder_that_exists_under_exactly_the_requested_spelling()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, "nameAlreadyExists"));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/Docs"), _ => Scripted.Json(OneDriveTestClient.ItemJson("fldr-docs", "Docs", folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("Docs"), CancellationToken.None);
    }

    /// <summary>Only <c>nameAlreadyExists</c> means "the folder is there now". Another <c>409</c> —
    /// <c>resourceModified</c>, <c>resourceLocked</c> — says nothing of the kind, and swallowing it would
    /// leave the caller writing into a folder that does not exist.</summary>
    [Theory]
    [InlineData("resourceModified")]
    [InlineData("resourceLocked")]
    public async Task EnsureFolderAsync_lets_any_other_conflict_surface(string code)
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.Conflict, code));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageConflictException>()).Which.Message.Should().Contain(code);
    }

    /// <summary>Sixteen uploads racing into the same new folder must not each issue a create per level: the
    /// adapter remembers what it has made and serialises the first arrival per path.</summary>
    [Fact]
    public async Task Sixteen_concurrent_ensures_create_each_level_once()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            request => Scripted.Json(OneDriveTestClient.ItemJson("fldr", NameOf(request), folder: true)));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None)));

        handler.GraphRequests().Should().HaveCount(3, "one create per level, however many callers raced");
    }

    /// <summary>A partition root may itself be nested — Graph addresses by path, so <c>team/ps-ps</c> costs
    /// nothing extra — and <c>team</c> then has to be created before <c>ps-ps</c> can be.</summary>
    [Fact]
    public async Task EnsureFolderAsync_creates_every_level_of_a_nested_partition_root()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive("business");
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            request => Scripted.Json(OneDriveTestClient.ItemJson("fldr", NameOf(request), folder: true)));

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(root: "team/ps-ps"), CancellationToken.None);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.GraphRequests().Where(r => r.Method == HttpMethod.Post)
            .Select(r => OneDriveTestClient.Decoded(r.Uri)).Should().Equal(
                "/v1.0/me/drive/root/children",
                "/v1.0/me/drive/root:/team:/children",
                "/v1.0/me/drive/root:/team/ps-ps:/children");
    }

    /// <summary>The folder memo only ever saves requests, so it has to forget a folder the adapter itself
    /// removed — remembering one that is no longer there would cost an upload, not a request.</summary>
    [Fact]
    public async Task A_folder_the_adapter_deleted_is_created_again_next_time()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraphContaining(HttpMethod.Post, "/children"),
            request => Scripted.Json(OneDriveTestClient.ItemJson("fldr", NameOf(request), folder: true)));
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([])));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/root:/ps-ps/a"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);
        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);
        await adapter.EnsureFolderAsync(ProviderPath.Parse("a/b"), CancellationToken.None);

        handler.RequestsMatching(OneDriveTestClient.WasGraphContaining(HttpMethod.Post, "/root:/ps-ps:/children"))
            .Should().HaveCount(2, "the deleted level is created again");
        handler.RequestsMatching(OneDriveTestClient.WasGraphContaining(HttpMethod.Post, "/root:/ps-ps/a:/children"))
            .Should().HaveCount(2, "and so is everything that was under it");
    }

    /// <summary>A driveItem with no usable name would fail <c>ProviderPath.Combine</c> with an
    /// <see cref="ArgumentException"/>, which is not a failure an adapter may let out (DS §5.4).</summary>
    [Fact]
    public async Task A_nameless_item_is_a_storage_failure_rather_than_an_argument_exception()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/odd.bin"),
            _ => Scripted.Json("{\"id\":\"x\",\"name\":\"\",\"size\":1}"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.StatAsync(ProviderPath.Parse("odd.bin"), CancellationToken.None);

        (await act.Should().ThrowAsync<StorageException>()).Which.Message.Should().Contain("no name");
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_deletes_only_an_empty_folder()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([])));
        handler.On(OneDriveTestClient.IsGraph(HttpMethod.Delete, "/root:/ps-ps/a"), _ => Scripted.Empty(HttpStatusCode.NoContent));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.GraphRequests()[0].QueryValue("$top").Should().Be("1");
        handler.RequestsMatching(OneDriveTestClient.WasGraph(HttpMethod.Delete, "/root:/ps-ps/a")).Should().ContainSingle();
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_leaves_an_occupied_folder_alone()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a:/children"),
            _ => Scripted.Json(OneDriveTestClient.ChildrenJson([OneDriveTestClient.ItemJson("c", "child.txt", size: 1)])));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);

        handler.RequestsMatching(request => request.Method == HttpMethod.Delete).Should().BeEmpty();
    }

    /// <summary>Best effort, per the contract (DS §5.2): an empty-folder cleanup never fails a caller's
    /// operation, whatever the provider says.</summary>
    [Fact]
    public async Task DeleteFolderIfEmptyAsync_never_throws()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(
            OneDriveTestClient.IsGraph(HttpMethod.Get, "/root:/ps-ps/a:/children"),
            _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Parse("a"), CancellationToken.None);
    }

    [Fact]
    public async Task DeleteFolderIfEmptyAsync_leaves_the_partition_root_alone()
    {
        var handler = new ScriptedHandler().WithToken();
        await using var adapter = OneDriveTestClient.Adapter(handler);

        await adapter.DeleteFolderIfEmptyAsync(ProviderPath.Root, CancellationToken.None);

        handler.GraphRequests().Should().BeEmpty("the partition root outlives the objects in it");
    }

    // ---- quota and health ---------------------------------------------------

    [Fact]
    public async Task GetQuotaAsync_reads_the_drives_quota()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive(total: 5_000, used: 1_250);

        await using var adapter = OneDriveTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(5_000, 1_250));
    }

    [Fact]
    public async Task GetQuotaAsync_of_an_unlimited_drive_reports_unknown()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive(total: null, used: null);

        await using var adapter = OneDriveTestClient.Adapter(handler);

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(new QuotaInfo(null, null));
    }

    /// <summary>The two drive reads take the SAME Graph document and DIFFERENT retry policies, so the
    /// difference is pinned rather than assumed: one <c>503</c> followed by a good answer leaves the health
    /// check reporting a failure after a single request, and the quota read succeeding on the second.
    ///
    /// <para>A health check is a cadence-driven sample, not a request a user is waiting on — against a dead
    /// account a retry ladder's backoff would dominate the check while telling us nothing the next sample
    /// would not. A quota read is the opposite: it is on the <c>partition add</c> path and in placement,
    /// where a caller IS waiting and a transient failure should be ridden out (DS §7.4).</para></summary>
    [Fact]
    public async Task One_503_fails_the_health_check_but_the_quota_read_rides_it_out()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));
        handler.WithDrive(total: 5_000, used: 1_250);

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: Ladder, timeProvider: new RecordingTimeProvider());

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Ok.Should().BeFalse("the health probe never retries");
        health.Error.Should().NotBeNullOrEmpty();
        handler.GraphRequests().Should().ContainSingle();

        (await adapter.GetQuotaAsync(CancellationToken.None)).Should().Be(
            new QuotaInfo(5_000, 1_250), "the quota read climbs the ladder and gets the good answer");
        handler.GraphRequests().Should().HaveCount(2, "one failed health probe, then one successful quota read");
    }

    /// <summary>And when the drive stays down, the quota read exhausts the ladder rather than failing on
    /// the first attempt.</summary>
    [Fact]
    public async Task GetQuotaAsync_gives_up_only_after_the_whole_ladder()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));

        await using var adapter = OneDriveTestClient.Adapter(handler, resilience: Ladder, timeProvider: new RecordingTimeProvider());

        var act = async () => await adapter.GetQuotaAsync(CancellationToken.None);

        await act.Should().ThrowAsync<StorageUnavailableException>();
        handler.GraphRequests().Should().HaveCount(Ladder.MaxAttempts);
    }

    /// <summary>The factory's drive probe retries too: a <c>partition add</c> is a request somebody is
    /// waiting on, and a blip must not turn into a failed add.</summary>
    [Fact]
    public async Task The_drive_probe_rides_out_a_transient_failure()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.On(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.ServiceUnavailable, "serviceNotAvailable"));
        handler.WithDrive("personal");

        await using var adapter = await OneDriveTestClient.Factory(handler)
            .CreateAsync(OneDriveTestClient.Partition(), CancellationToken.None);

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.ProviderSha256);
        handler.GraphRequests().Should().HaveCount(2);
    }

    [Fact]
    public async Task CheckHealthAsync_reports_the_quota_it_read()
    {
        var handler = new ScriptedHandler().WithToken().WithDrive(total: 9, used: 3);

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);

        health.Ok.Should().BeTrue();
        health.Quota.Should().Be(new QuotaInfo(9, 3));
    }

    /// <summary>A revoked grant is the one failure no later sample can fix, so it is THROWN rather than
    /// flattened into a report: <c>HealthService</c> records a thrown auth failure as
    /// <c>authFailure: true</c> and flips the partition to <c>unreachable</c> on the first failed sweep
    /// (FS §4.3).</summary>
    [Fact]
    public async Task CheckHealthAsync_lets_an_auth_failure_propagate()
    {
        var handler = new ScriptedHandler().WithToken();
        handler.Always(OneDriveTestClient.IsDrive, _ => OneDriveTestClient.GraphError(HttpStatusCode.Unauthorized, "unauthenticated"));

        await using var adapter = OneDriveTestClient.Adapter(handler);

        var act = async () => await adapter.CheckHealthAsync(CancellationToken.None);

        await act.Should().ThrowAsync<StorageAuthException>();
    }

    private static int TokenRequests(ScriptedHandler handler) =>
        handler.RequestsMatching(request => request.Uri.Host.Contains("login.microsoftonline.com", StringComparison.Ordinal)).Count;

    private static string NameOf(HttpRequestMessage request)
    {
        var body = request.Content?.ReadAsStringAsync(CancellationToken.None).GetAwaiter().GetResult() ?? "{}";
        return System.Text.Json.JsonDocument.Parse(body).RootElement.GetProperty("name").GetString() ?? "";
    }

    private static string QuickXorOf(byte[] payload)
    {
        var hash = new QuickXorHash();
        hash.Append(payload);
        return hash.FinishBase64();
    }
}

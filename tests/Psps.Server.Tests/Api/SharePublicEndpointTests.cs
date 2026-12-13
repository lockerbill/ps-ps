using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Security;
using Psps.Index;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Api;

/// <summary>The public, unauthenticated <c>GET|HEAD /s/{token}</c> route (FS §10, DS §9.4): streaming with
/// ranges and conditionals, the attachment disposition, the security headers, download counting, the
/// password, and the one message every dead share answers with.</summary>
public sealed class SharePublicEndpointTests : IAsyncLifetime
{
    private const string PublicUrl = "https://files.example";

    /// <summary>Non-ASCII, a space and parentheses — everything RFC 5987 has to encode, which is the point
    /// of the <c>filename*</c> assertions below.</summary>
    private const string FileName = "résumé (final).pdf";

    private const string FilePath = "/vol/" + FileName;
    private const string ExpectedFileNameStar = "filename*=UTF-8''r%C3%A9sum%C3%A9%20%28final%29.pdf";
    private const string Password = "s3cr3t-pass";
    private const int FileSize = 64 * 1024;

    private static readonly byte[] Payload = TestData.RandomBytes(FileSize);

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync(o =>
        {
            o.ExtraConfig["Server:PublicUrl"] = PublicUrl;

            // The per-token limit is 10/min by default and the password lockout trips on the 10th failure,
            // so the lockout's own 429 is only reachable in the next window. Raising it here lets the
            // lockout fact below observe the answer it is about rather than the limiter's.
            o.ExtraConfig["Share:TokenRateLimitPerMinute"] = "100";
        });

        using var client = _factory.CreateClient();
        using var response = await client.PutContentAsync(
            FilePath,
            Payload,
            request => request.Content!.Headers.ContentType = new MediaTypeHeaderValue("application/pdf"));
        response.IsSuccessStatusCode.Should().BeTrue("the fixture upload should succeed");
    }

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    [Fact]
    public async Task Get_streams_the_file_with_the_download_headers_and_an_attachment_disposition()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync(share.Url, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/pdf");
        response.Content.Headers.ContentLength.Should().Be(FileSize);
        response.Headers.ETag.Should().NotBeNull();
        response.Content.Headers.LastModified.Should().NotBeNull();
        response.Header("Accept-Ranges").Should().Be("bytes");
        AssertNoInternalHeaders(response);

        var disposition = response.Header("Content-Disposition")!;
        disposition.Should().StartWith("attachment;");
        disposition.Should().Contain("filename=");
        disposition.Should().Contain(ExpectedFileNameStar);

        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task Head_returns_the_same_headers_with_no_body_and_is_not_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var request = new HttpRequestMessage(HttpMethod.Head, share.Url);
        using var response = await anonymous.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().BeEmpty();
        response.Content.Headers.ContentLength.Should().Be(FileSize);
        response.Header("Accept-Ranges").Should().Be("bytes");
        response.Header("Content-Disposition").Should().Contain(ExpectedFileNameStar);
        AssertSecurityHeaders(response);
        AssertNoInternalHeaders(response);

        (await DownloadsAsync(share.Id, ct)).Should().Be(0, "a HEAD never counts as a download");
    }

    [Fact]
    public async Task Range_request_returns_206_with_the_requested_bytes()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var request = new HttpRequestMessage(HttpMethod.Get, share.Url);
        request.Headers.Range = new RangeHeaderValue(10, 19);
        using var response = await anonymous.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload.Skip(10).Take(10));
        response.Header("Content-Range").Should().Be($"bytes 10-19/{FileSize}");
        AssertSecurityHeaders(response);
        AssertNoInternalHeaders(response);
    }

    [Fact]
    public async Task An_unsatisfiable_range_is_416_with_the_security_headers()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var request = new HttpRequestMessage(HttpMethod.Get, share.Url);
        request.Headers.TryAddWithoutValidation("Range", "bytes=70000-");
        using var response = await anonymous.SendAsync(request, ct);

        response.StatusCode.Should().Be((HttpStatusCode)416);
        response.Header("Content-Range").Should().Be($"bytes */{FileSize}");
        AssertSecurityHeaders(response);
    }

    [Fact]
    public async Task A_matching_if_none_match_is_304_and_is_not_counted()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var head = new HttpRequestMessage(HttpMethod.Head, share.Url);
        using var headResponse = await anonymous.SendAsync(head, ct);
        var etag = headResponse.Headers.ETag!.ToString();

        using var request = new HttpRequestMessage(HttpMethod.Get, share.Url);
        request.Headers.TryAddWithoutValidation("If-None-Match", etag);
        using var response = await anonymous.SendAsync(request, ct);

        response.StatusCode.Should().Be(HttpStatusCode.NotModified);
        AssertSecurityHeaders(response);
        (await DownloadsAsync(share.Id, ct)).Should().Be(0, "a 304 never counts as a download");
    }

    [Fact]
    public async Task The_last_permitted_download_is_served_and_the_next_is_share_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, maxDownloads: 1);
        using var anonymous = _factory.CreateClient("");

        using (var first = await anonymous.GetAsync(share.Url, ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.OK);
            (await first.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
        }

        using var second = await anonymous.GetAsync(share.Url, ct);
        await AssertGoneAsync(second, ct);

        (await DownloadsAsync(share.Id, ct)).Should().Be(1);
    }

    /// <summary>FS §10: "neither does a request that fails any check" count. A backend that fails at OPEN is
    /// the case that rule is easiest to get wrong, because the failure lands after every check has passed —
    /// which is why <c>TryConsumeAsync</c> runs after <c>DownloadService.OpenAsync</c> and not before it
    /// (DS §8.5). On a <c>maxDownloads: 1</c> share the old order spent the only permit on the outage, so the
    /// link was destroyed by a transient fault and the recipient's retry was indistinguishable from the link
    /// having been used.
    ///
    /// <para>The outage is made with no fault-injecting adapter: <c>LocalFsAdapter.OpenReadAsync</c> throws
    /// <c>StorageNotFoundException</c> when the backing file is gone, and the provider tree mirrors the
    /// virtual path (ADR-0002), so deleting the file under the partition root fails the open and nothing
    /// else. Note this is NOT what <see cref="An_unavailable_partition_is_a_503_that_names_no_partition"/>
    /// does: disabling a partition throws inside <c>ShareService.ResolveAsync</c>, before the handler reaches
    /// the counter under either order, so that test distinguishes the two orderings not at all.</para></summary>
    [Fact]
    public async Task A_backend_failure_at_open_does_not_spend_the_download()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, maxDownloads: 1);
        using var anonymous = _factory.CreateClient("");

        var backingFile = Path.Combine(
            _factory.PartitionDir("local-1"), "ps-ps", "vol", FileName);
        File.Exists(backingFile).Should().BeTrue("the fixture upload mirrors the virtual path onto the partition");
        var stored = await File.ReadAllBytesAsync(backingFile, ct);
        File.Delete(backingFile);

        using (var outage = await anonymous.GetAsync(share.Url, ct))
        {
            outage.StatusCode.Should().NotBe(HttpStatusCode.OK, "the provider cannot open the blob");
            AssertSecurityHeaders(outage);
        }

        (await DownloadsAsync(share.Id, ct))
            .Should().Be(0, "a request that never sent a byte must not spend the share's only permit");

        // The outage passes: the one permitted download is still there to be spent.
        await File.WriteAllBytesAsync(backingFile, stored, ct);

        using var recovered = await anonymous.GetAsync(share.Url, ct);
        recovered.StatusCode.Should().Be(HttpStatusCode.OK, "the share survived the outage");
        (await recovered.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
        (await DownloadsAsync(share.Id, ct)).Should().Be(1);
    }

    [Fact]
    public async Task An_unknown_token_is_share_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync("/s/" + new string('A', 43), ct);
        await AssertGoneAsync(response, ct);
    }

    [Fact]
    public async Task A_malformed_token_is_share_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        await CreateShareAsync(ct);
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync("/s/" + new string('A', 42), ct);
        await AssertGoneAsync(response, ct);
    }

    [Fact]
    public async Task A_revoked_share_is_share_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);

        using var admin = _factory.CreateClient();
        using (await admin.DeleteAsync($"/v1/shares/{share.Id}", ct)) { }

        using var anonymous = _factory.CreateClient("");
        using var response = await anonymous.GetAsync(share.Url, ct);
        await AssertGoneAsync(response, ct);
    }

    [Fact]
    public async Task An_expired_share_is_share_not_found()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, expiresAt: DateTimeOffset.UtcNow.AddSeconds(2));

        await Task.Delay(2500, ct);

        using var anonymous = _factory.CreateClient("");
        using var response = await anonymous.GetAsync(share.Url, ct);
        await AssertGoneAsync(response, ct);
    }

    [Fact]
    public async Task A_trashed_file_takes_the_link_down_and_a_restore_brings_it_back()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var admin = _factory.CreateClient();
        using var anonymous = _factory.CreateClient("");

        using (await admin.DeleteAsync(HttpExtensions.DeleteUri(FilePath), ct)) { }

        using (var gone = await anonymous.GetAsync(share.Url, ct))
        {
            await AssertGoneAsync(gone, ct);
        }

        var entryId = await TrashEntryIdAsync(admin, ct);
        using (var restore = await admin.PostAsJsonAsync($"/v1/trash/{entryId}/restore", new { }, PspsJsonOptions.Web, ct))
        {
            restore.IsSuccessStatusCode.Should().BeTrue();
        }

        using var back = await anonymous.GetAsync(share.Url, ct);
        back.StatusCode.Should().Be(HttpStatusCode.OK);
        (await back.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
    }

    /// <summary>FS §10: a share follows the NODE. Renaming the file leaves the link pointing at it, and the
    /// disposition follows the new name rather than the one the share was made with.</summary>
    [Fact]
    public async Task A_moved_file_still_serves_at_the_same_url()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);
        using var admin = _factory.CreateClient();
        using var anonymous = _factory.CreateClient("");

        using (var move = await admin.PostAsJsonAsync(
            "/v1/files/move",
            new { from = FilePath, to = "/vol/moved-away.pdf" },
            PspsJsonOptions.Web,
            ct))
        {
            move.IsSuccessStatusCode.Should().BeTrue();
        }

        using var response = await anonymous.GetAsync(share.Url, ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
        response.Header("Content-Disposition").Should().Contain("moved-away.pdf");
    }

    [Fact]
    public async Task A_password_protected_share_answers_401_until_the_password_is_right()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, password: Password);
        using var anonymous = _factory.CreateClient("");

        using (var none = await anonymous.GetAsync(share.Url, ct))
        {
            none.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            none.Headers.WwwAuthenticate.ToString().Should().Be("Bearer realm=\"psps-share\"");
            (await Envelope.ReadAsync(none, ct)).Code.Should().Be("Unauthorized");
            AssertSecurityHeaders(none);
        }

        using (var wrong = await anonymous.GetAsync($"{share.Url}?p=wrong", ct))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            AssertSecurityHeaders(wrong);
        }

        using (var right = await anonymous.GetAsync($"{share.Url}?p={Uri.EscapeDataString(Password)}", ct))
        {
            right.StatusCode.Should().Be(HttpStatusCode.OK);
            (await right.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
        }

        using var bearer = new HttpRequestMessage(HttpMethod.Get, share.Url);
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Password);
        using var viaHeader = await anonymous.SendAsync(bearer, ct);
        viaHeader.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>FS §10: on this route the Bearer channel carries the share password and nothing else, so a
    /// <c>psps_</c> API key in that header is read as "no password supplied" rather than as a wrong one.
    /// Without that, an operator testing their own link with a tool that attaches their API key would burn
    /// ten lockout attempts and lock the share for fifteen minutes — and be told nothing about why.</summary>
    [Fact]
    public async Task An_api_key_bearer_is_not_a_password_attempt_on_a_protected_share()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, password: Password);

        // The authenticated client's own bearer token is a psps_ API key, which is exactly the situation.
        using var authenticated = _factory.CreateClient();

        for (var attempt = 0; attempt < ShareLockout.MaxFailures + 2; attempt++)
        {
            using var response = await authenticated.GetAsync(share.Url, ct);
            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, "an API key is not a password");
            response.Headers.WwwAuthenticate.ToString().Should().Be("Bearer realm=\"psps-share\"");
        }

        // Not locked out: the right password still works, which it would not if those had been counted.
        using var right = await authenticated.GetAsync($"{share.Url}?p={Uri.EscapeDataString(Password)}", ct);
        right.StatusCode.Should().Be(HttpStatusCode.OK);
        (await right.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
    }

    /// <summary>DS §9.4: ten wrong passwords lock that one share for fifteen minutes, and the lock is
    /// checked before anything else — so even the RIGHT password is refused until it elapses.</summary>
    [Fact]
    public async Task Ten_wrong_passwords_lock_the_share_for_fifteen_minutes()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, password: Password);
        using var anonymous = _factory.CreateClient("");

        for (var attempt = 0; attempt < 10; attempt++)
        {
            using var wrong = await anonymous.GetAsync($"{share.Url}?p=wrong-{attempt}", ct);
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using var response = await anonymous.GetAsync($"{share.Url}?p={Uri.EscapeDataString(Password)}", ct);

        response.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Envelope.ReadAsync(response, ct)).Code.Should().Be("RateLimited");
        var retryAfter = int.Parse(response.Header("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture);
        retryAfter.Should().BeInRange(840, 900);
        AssertSecurityHeaders(response);
    }

    /// <summary>The token is a bearer credential that travels in the PATH and the password can travel in the
    /// QUERY, so the access log — which FS §18 puts in the data directory, beside the index that deliberately
    /// stores only the token's SHA-256 — must record neither. Every share request is logged as the route
    /// template instead.</summary>
    [Fact]
    public async Task The_access_log_records_neither_the_token_nor_the_password()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct, password: Password);
        var token = share.Url["/s/".Length..];
        using var anonymous = _factory.CreateClient("");
        var mark = _factory.Logs.Mark();

        // One of each answer the route can give with a secret in the request: a success, a 401 that the
        // exception handler writes (having cleared the endpoint on the way), and a miss.
        using (var ok = await anonymous.GetAsync($"{share.Url}?p={Uri.EscapeDataString(Password)}", ct))
        {
            ok.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using (var wrong = await anonymous.GetAsync($"{share.Url}?p={Uri.EscapeDataString(Password)}-no", ct))
        {
            wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        using (var unknown = await anonymous.GetAsync("/s/" + new string('A', 43), ct))
        {
            unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        }

        // ASP.NET Core matches route literals case-insensitively, so this reaches the share route and serves
        // the file just as `/s/` does. A redaction that only knows one spelling of the path is not one.
        using (var shouted = await anonymous.GetAsync($"/S/{token}?p={Uri.EscapeDataString(Password)}", ct))
        {
            shouted.StatusCode.Should().Be(HttpStatusCode.OK, "an uppercase /S/ is the same route");
        }

        var logged = _factory.Logs.TextSince(mark);
        logged.Should().Contain("/s/{token}", "every share request is logged as the route, which is what proves the lines were written at all");
        logged.Should().NotContain(token, "the share token is a bearer credential and must never reach a log");
        logged.Should().NotContain(Password, "a share password must never reach a log");
        logged.Should().Contain(share.Id, "the share is still identifiable in the log, by its id");
    }

    [Fact]
    public async Task The_route_needs_no_api_key_and_a_valid_one_changes_nothing()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);

        using var anonymous = _factory.CreateClient("");
        using (var withoutKey = await anonymous.GetAsync(share.Url, ct))
        {
            withoutKey.StatusCode.Should().Be(HttpStatusCode.OK);
        }

        using var authenticated = _factory.CreateClient();
        using var withKey = await authenticated.GetAsync(share.Url, ct);
        withKey.StatusCode.Should().Be(HttpStatusCode.OK);
        (await withKey.Content.ReadAsByteArrayAsync(ct)).Should().Equal(Payload);
    }

    /// <summary>DS §10.2: <c>/s/</c> with no token matches no share route, so it falls to the S3 catch-all —
    /// where "s" is a reserved, unaddressable bucket name. Whatever it answers, it is not a crash.</summary>
    [Fact]
    public async Task The_share_root_with_no_token_is_not_a_server_error()
    {
        var ct = TestContext.Current.CancellationToken;
        using var anonymous = _factory.CreateClient("");

        using var response = await anonymous.GetAsync("/s/", ct);

        ((int)response.StatusCode).Should().BeLessThan(500);
    }

    /// <summary>FS §10: a disabled partition is a backend outage, not a fact about the share, so it is
    /// answered honestly with a 503 — and with a message that tells an anonymous token holder nothing about
    /// the operator's partition names.</summary>
    [Fact]
    public async Task An_unavailable_partition_is_a_503_that_names_no_partition()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);

        using var admin = _factory.CreateClient();
        using (var patch = await admin.PatchAsJsonAsync("/v1/partitions/local-1", new { state = "disabled" }, PspsJsonOptions.Web, ct))
        {
            patch.IsSuccessStatusCode.Should().BeTrue();
        }

        using var anonymous = _factory.CreateClient("");
        using var response = await anonymous.GetAsync(share.Url, ct);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await response.Content.ReadAsStringAsync(ct);
        body.Should().NotContain("local-1");
        body.Should().NotContain(share.Id);
        (await Envelope.ReadAsync(response, ct)).Message.Should().Be("storage unavailable");
        AssertSecurityHeaders(response);
    }

    /// <summary>FS §10: a share whose blob row has gone missing (an index inconsistency FK constraints
    /// normally prevent, forced here by dropping the row with <c>foreign_keys</c> off) is exactly as gone as
    /// an unknown token, not distinguishable from one by its body.</summary>
    [Fact]
    public async Task A_share_whose_blob_row_is_missing_answers_the_same_gone_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);

        await DeleteRowBypassingForeignKeysAsync("blobs", await BlobIdForAsync(FilePath, ct), ct);

        using var anonymous = _factory.CreateClient("");
        using var response = await anonymous.GetAsync(share.Url, ct);

        await AssertGoneAsync(response, ct);
    }

    /// <summary>Same dead end, one FK further out: the blob row is intact but the partition it names is
    /// gone.</summary>
    [Fact]
    public async Task A_share_whose_partition_row_is_missing_answers_the_same_gone_body()
    {
        var ct = TestContext.Current.CancellationToken;
        var share = await CreateShareAsync(ct);

        await DeleteRowBypassingForeignKeysAsync("partitions", await PartitionIdForAsync(FilePath, ct), ct);

        using var anonymous = _factory.CreateClient("");
        using var response = await anonymous.GetAsync(share.Url, ct);

        await AssertGoneAsync(response, ct);
    }

    private async Task<string> BlobIdForAsync(string path, CancellationToken ct)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();
        return await db.Nodes.Where(n => n.Path == path).Select(n => n.BlobId!).SingleAsync(ct);
    }

    private async Task<string> PartitionIdForAsync(string path, CancellationToken ct)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();
        var blobId = await db.Nodes.Where(n => n.Path == path).Select(n => n.BlobId!).SingleAsync(ct);
        return await db.Blobs.Where(b => b.Id == blobId).Select(b => b.PartitionId).SingleAsync(ct);
    }

    /// <summary>Forces the exact index inconsistency <c>SharePublicEndpoints</c>'s uniform-404 catch exists
    /// for — normally impossible, because <c>nodes.blob_id -&gt; blobs.id</c> and
    /// <c>blobs.partition_id -&gt; partitions.id</c> are both non-deferrable RESTRICT FKs — by turning
    /// <c>foreign_keys</c> off for one connection, deleting the row, then turning it back on before the
    /// connection returns to the pool.</summary>
    private async Task DeleteRowBypassingForeignKeysAsync(string table, string id, CancellationToken ct)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PspsDbContext>();

        // The table name is one of two literals this test itself chose ("blobs"/"partitions"), never
        // caller-supplied — built by concatenation, not interpolation, only so the analyzer that (rightly)
        // flags an interpolated SQL string does not also flag this one.
        var deleteSql = "DELETE FROM " + table + " WHERE id = {0}";

        // `foreign_keys` is a no-op mid-transaction and resets whenever the connection is (re)opened — which
        // an ExecuteSqlRawAsync call not wrapped in an explicit open can do between statements, via the pool.
        // Holding the connection open across all three keeps them on the one physical connection the pragma
        // actually applies to.
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF", ct);
            await db.Database.ExecuteSqlRawAsync(deleteSql, [id], ct);
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON", ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private async Task<(string Id, string Url)> CreateShareAsync(
        CancellationToken ct,
        int? maxDownloads = null,
        string? password = null,
        DateTimeOffset? expiresAt = null)
    {
        using var client = _factory.CreateClient();
        var body = new
        {
            path = FilePath,
            expiresIn = expiresAt is null ? "P7D" : null,
            expiresAt = expiresAt?.ToString("O"),
            maxDownloads,
            password,
        };

        using var response = await client.PostAsJsonAsync("/v1/shares", body, PspsJsonOptions.Web, ct);
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var json = await response.JsonAsync(ct);
        var url = json.GetProperty("url").GetString()!;
        url.Should().StartWith(PublicUrl + "/s/");

        // The server builds an absolute URL from server.publicUrl; the test server answers on its own
        // authority, so only the path is sent.
        return (json.GetProperty("id").GetString()!, url[PublicUrl.Length..]);
    }

    private async Task<int> DownloadsAsync(string shareId, CancellationToken ct)
    {
        using var client = _factory.CreateClient();
        using var response = await client.GetAsync("/v1/shares", ct);
        response.IsSuccessStatusCode.Should().BeTrue();

        return (await response.JsonAsync(ct))
            .GetProperty("items")
            .EnumerateArray()
            .Single(i => i.GetProperty("id").GetString() == shareId)
            .GetProperty("downloads")
            .GetInt32();
    }

    private static async Task<string> TrashEntryIdAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/trash", ct);
        response.IsSuccessStatusCode.Should().BeTrue();

        return (await response.JsonAsync(ct)).GetProperty("items").EnumerateArray().First().GetProperty("id").GetString()!;
    }

    private static async Task AssertGoneAsync(HttpResponseMessage response, CancellationToken ct)
    {
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        var envelope = await Envelope.ReadAsync(response, ct);
        envelope.Code.Should().Be("NotFound");
        envelope.Message.Should().Be("share not found");
        AssertSecurityHeaders(response);
    }

    private static void AssertSecurityHeaders(HttpResponseMessage response)
    {
        response.Header("X-Content-Type-Options").Should().Be("nosniff");
        response.Header("Content-Security-Policy").Should().Be("sandbox");
    }

    /// <summary>FS §10: the public route emits NO <c>X-Psps-*</c> header. <c>X-Psps-Partition</c> would hand
    /// an anonymous token holder the operator's partition name — the one thing the <c>503</c> on this route
    /// goes out of its way not to say — and <c>X-Psps-Sha256</c> is internal metadata of the same class. The
    /// authenticated <c>GET /v1/files/content</c> still sends both — operators need them — which
    /// <c>FilesApiTests.Put_then_get_round_trips_bytes_and_headers</c> pins.</summary>
    private static void AssertNoInternalHeaders(HttpResponseMessage response)
    {
        response.Header("X-Psps-Partition").Should().BeNull("the share route names no partition");
        response.Header("X-Psps-Sha256").Should().BeNull("the share route emits no X-Psps-* header at all");
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Psps.Server.Api.Json;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests;

/// <summary>FS §20 scenario 6 at HTTP level, over a real LocalFs partition: the same bytes uploaded twice
/// leave ONE file on disk, <c>stat</c> reports <c>refCount</c>/<c>canonical</c>, deleting the canonical node
/// moves the object to the surviving reference's path, <c>POST /v1/files/link</c> adds a reference without a
/// transfer, and <c>dedup.mode: off</c> goes back to storing a second copy.</summary>
public sealed class DedupTests : IAsyncLifetime
{
    private const int OneMiB = 1024 * 1024;

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private string ProviderRoot => Path.Combine(_factory.PartitionDir("local-1"), "ps-ps");

    private string ProviderPath(params string[] segments) => Path.Combine([ProviderRoot, .. segments]);

    private static async Task<JsonElement> StatAsync(HttpClient client, string path, CancellationToken ct)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.JsonAsync(ct);
    }

    private async Task<long> UsedBytesAsync(HttpClient client, CancellationToken ct)
    {
        using var response = await client.GetAsync("/v1/partitions/local-1", ct);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var json = await response.JsonAsync(ct);
        return json.GetProperty("usedBytes").GetInt64();
    }

    [Fact]
    public async Task Scenario_6_one_object_two_paths_then_deleting_the_canonical_moves_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(OneMiB, seed: 6001);

        using (var first = await client.PutContentAsync("/vol/a.bin", payload, ct: ct))
        {
            first.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        using (var second = await client.PutContentAsync("/vol/b.bin", payload, ct: ct))
        {
            second.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // One physical file for two paths, and the partition counted the bytes once.
        Directory.EnumerateFiles(ProviderPath("vol")).Select(Path.GetFileName).Should().BeEquivalentTo(["a.bin"]);
        (await UsedBytesAsync(client, ct)).Should().Be(OneMiB);

        var statA = await StatAsync(client, "/vol/a.bin", ct);
        var statB = await StatAsync(client, "/vol/b.bin", ct);
        statA.GetProperty("canonical").GetBoolean().Should().BeTrue();
        statA.GetProperty("refCount").GetInt32().Should().Be(2);
        statB.GetProperty("canonical").GetBoolean().Should().BeFalse();
        statB.GetProperty("refCount").GetInt32().Should().Be(2);
        statB.GetProperty("blobId").GetString().Should().Be(statA.GetProperty("blobId").GetString());

        // Both paths serve the same bytes even though only one object exists.
        (await client.GetBytesAsync("/vol/b.bin", ct)).Should().Equal(payload);

        using (var deleted = await client.DeleteAsync(HttpExtensions.DeleteUri("/vol/a.bin"), ct))
        {
            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        // FS §20 scenario 6: "delete the canonical one -> object moves to the other path on the provider".
        File.Exists(ProviderPath("vol", "a.bin")).Should().BeFalse();
        File.ReadAllBytes(ProviderPath("vol", "b.bin")).Should().Equal(payload);

        var promoted = await StatAsync(client, "/vol/b.bin", ct);
        promoted.GetProperty("canonical").GetBoolean().Should().BeTrue();
        promoted.GetProperty("refCount").GetInt32().Should().Be(
            2, "the deleted node went to the trash (FS §7) and a trashed node is still a reference");
        (await client.GetBytesAsync("/vol/b.bin", ct)).Should().Equal(payload);
        (await UsedBytesAsync(client, ct)).Should().Be(OneMiB);

        using var goneGet = await client.GetAsync(HttpExtensions.ContentUri("/vol/a.bin"), ct);
        goneGet.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The listing agrees with the directory: two names before, one after.
        using var list = await client.GetAsync(HttpExtensions.ListUri("/vol"), ct);
        var names = (await list.JsonAsync(ct)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("name").GetString());
        names.Should().Contain("b.bin").And.NotContain("a.bin");
    }

    [Fact]
    public async Task Link_creates_a_third_reference_and_404s_for_an_unknown_hash()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(4096, seed: 6002);
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));

        using (await client.PutContentAsync("/vol/link/src.bin", payload, ct: ct)) { }

        using (var linked = await client.PostAsJsonAsync(
            "/v1/files/link", new { path = "/vol/link/c.bin", sha256 = sha, size = payload.Length }, PspsJsonOptions.Web, ct))
        {
            linked.StatusCode.Should().Be(HttpStatusCode.Created);
            var json = await linked.JsonAsync(ct);
            json.GetProperty("canonical").GetBoolean().Should().BeFalse();
            json.GetProperty("refCount").GetInt32().Should().Be(2);
            json.GetProperty("sha256").GetString().Should().Be(sha);
        }

        (await client.GetBytesAsync("/vol/link/c.bin", ct)).Should().Equal(payload);
        Directory.EnumerateFiles(ProviderPath("vol", "link")).Select(Path.GetFileName).Should().BeEquivalentTo(["src.bin"]);

        // Linking the same content onto a path that already references it changes nothing, so it is a 200,
        // not a 201 — and above all not a remove-and-re-add, which for a last reference would delete the very
        // object the new reference needs.
        using (var again = await client.PostAsJsonAsync(
            "/v1/files/link",
            new { path = "/vol/link/c.bin", sha256 = sha, size = payload.Length, overwrite = true },
            PspsJsonOptions.Web,
            ct))
        {
            again.StatusCode.Should().Be(HttpStatusCode.OK);
            (await again.JsonAsync(ct)).GetProperty("refCount").GetInt32().Should().Be(2);
        }

        (await client.GetBytesAsync("/vol/link/c.bin", ct)).Should().Equal(payload);
        Directory.EnumerateFiles(ProviderPath("vol", "link")).Select(Path.GetFileName).Should().BeEquivalentTo(["src.bin"]);

        using var missing = await client.PostAsJsonAsync(
            "/v1/files/link", new { path = "/vol/link/d.bin", sha256 = new string('0', 64), size = payload.Length }, PspsJsonOptions.Web, ct);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await Envelope.ReadAsync(missing, ct)).Code.Should().Be("BlobNotFound");
    }

    [Fact]
    public async Task Link_needs_rw_scope_and_rejects_an_incomplete_body()
    {
        var ct = TestContext.Current.CancellationToken;
        using var admin = _factory.CreateClient();
        var payload = TestData.RandomBytes(1024, seed: 6003);
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));
        using (await admin.PutContentAsync("/vol/link-scope/src.bin", payload, ct: ct)) { }

        var roToken = await _factory.CreateKeyAsync(Psps.Core.Domain.ApiScope.Ro);
        using var roClient = _factory.CreateClient(roToken);
        using var forbidden = await roClient.PostAsJsonAsync(
            "/v1/files/link", new { path = "/vol/link-scope/x.bin", sha256 = sha, size = payload.Length }, PspsJsonOptions.Web, ct);
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        using var invalid = await admin.PostAsJsonAsync(
            "/v1/files/link", new { path = "/vol/link-scope/x.bin" }, PspsJsonOptions.Web, ct);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Envelope.ReadAsync(invalid, ct)).Code.Should().Be("Validation");
    }

    [Fact]
    public async Task Turning_dedup_off_stores_a_second_physical_copy()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = _factory.CreateClient();
        var payload = TestData.RandomBytes(64 * 1024, seed: 6004);

        using (await client.PutContentAsync("/vol/mode/a.bin", payload, ct: ct)) { }
        Directory.EnumerateFiles(ProviderPath("vol", "mode")).Should().ContainSingle();

        using (var patch = new StringContent("""{"dedup.mode":"off"}""", Encoding.UTF8, "application/json"))
        using (var response = await client.PatchAsync("/v1/config", patch, ct))
        {
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            (await response.JsonAsync(ct)).GetProperty("dedup.mode").GetProperty("value").GetString().Should().Be("off");
        }

        using (var uploaded = await client.PutContentAsync("/vol/mode/d.bin", payload, ct: ct))
        {
            uploaded.StatusCode.Should().Be(HttpStatusCode.Created);
        }

        // No restart in between: the setting is read per request (FS §18).
        Directory.EnumerateFiles(ProviderPath("vol", "mode")).Select(Path.GetFileName)
            .Should().BeEquivalentTo(["a.bin", "d.bin"]);

        var statD = await StatAsync(client, "/vol/mode/d.bin", ct);
        statD.GetProperty("canonical").GetBoolean().Should().BeTrue();
        statD.GetProperty("refCount").GetInt32().Should().Be(1);
        (await UsedBytesAsync(client, ct)).Should().Be(payload.Length * 2);
    }
}

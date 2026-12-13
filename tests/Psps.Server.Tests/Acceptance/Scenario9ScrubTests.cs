using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Acceptance;

/// <summary>FS §20 scenario 9 end to end — "corrupt a file directly in a provider UI → the next scrub flags
/// <c>hash-mismatch</c>; <c>psps integrity list</c> shows it" — over the real server and a real LocalFs
/// partition, with the byte flipped on disk behind the proxy's back exactly as a provider UI would.
///
/// <para>The scenario also pins the LIMIT of the cheap level. LocalFs exposes no checksum of its own, so a
/// <c>metadata</c> scrub can only confirm the object is there and the right length — it reports <c>ok</c>
/// with the detail <c>size only</c>, and it is <c>full</c> that catches the corruption (FS §8.2).</para></summary>
public sealed class Scenario9ScrubTests : IAsyncLifetime
{
    private const string Corrupted = "/vol/f2.bin";
    private const string Vanished = "/vol/f4.bin";

    private PspsFactory _factory = null!;

    public async ValueTask InitializeAsync() => _factory = await PspsFactory.CreateAsync();

    public async ValueTask DisposeAsync() => await _factory.DisposeAsync();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string ObjectPath(string virtualPath) =>
        Path.Combine(_factory.PartitionDir("local-1"), "ps-ps", virtualPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    private async Task ScrubAsync(HttpClient client, string level)
    {
        using var response = await client.PostAsJsonAsync("/v1/integrity/scrub", new { level }, Ct);
        await JobsHttp.AwaitSuccessAsync(client, response, JobKinds.Scrub, Ct);
    }

    private async Task<string> IntegrityOfAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(HttpExtensions.StatUri(path), Ct);
        response.EnsureSuccessStatusCode();
        return (await response.JsonAsync(Ct)).GetProperty("integrity").GetString()!;
    }

    private async Task<JsonElement> IssuesAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/integrity/issues", Ct);
        response.EnsureSuccessStatusCode();
        return await response.JsonAsync(Ct);
    }

    private async Task<JsonElement> IntegrityCountsAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/v1/status", Ct);
        response.EnsureSuccessStatusCode();
        return (await response.JsonAsync(Ct)).GetProperty("integrity");
    }

    [Fact]
    public async Task A_byte_flipped_on_the_provider_is_caught_by_a_full_scrub_and_listed_everywhere()
    {
        using var client = _factory.CreateClient();

        var payloads = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < 5; i++)
        {
            var path = $"/vol/f{i}.bin";
            payloads[path] = TestData.RandomBytes(4096, seed: 9000 + i);
            using var put = await client.PutContentAsync(path, payloads[path], ct: Ct);
            put.IsSuccessStatusCode.Should().BeTrue("uploading {0} should succeed", path);
        }

        // 1. Corrupt one file the way a provider's own web UI would: same name, same length, one byte different.
        var file = ObjectPath(Corrupted);
        var onDisk = await File.ReadAllBytesAsync(file, Ct);
        onDisk.Length.Should().Be(4096);
        onDisk[2048] ^= 0xFF;
        await File.WriteAllBytesAsync(file, onDisk, Ct);

        // 2. The cheap level cannot see it: LocalFs reports no checksum, so existence and size are all there
        //    is to check, and both still hold.
        await ScrubAsync(client, "metadata");
        (await IntegrityOfAsync(client, Corrupted)).Should().Be("ok",
            "a provider with no hash of its own can only be asked whether the object is there and how long it is");

        // 3. The full level reads the bytes back and recomputes SHA-256.
        await ScrubAsync(client, "full");
        (await IntegrityOfAsync(client, Corrupted)).Should().Be("hash-mismatch");

        // 4. The issue list names the path an operator has to go and look at.
        var issues = await IssuesAsync(client);
        var issue = issues.GetProperty("items").EnumerateArray().Should().ContainSingle().Subject;
        issue.GetProperty("verifyStatus").GetString().Should().Be("hash-mismatch");
        issue.GetProperty("verifyDetail").GetString().Should().StartWith("sha256 expected ");
        issue.GetProperty("partition").GetProperty("name").GetString().Should().Be("local-1");
        issue.GetProperty("paths").EnumerateArray().Select(p => p.GetString()).Should().Equal(Corrupted);
        issue.GetProperty("lastVerifiedAt").ValueKind.Should().NotBe(JsonValueKind.Null);

        // 5. A listing carries the same field, so a client that never asks about integrity still sees it.
        using (var listed = await client.GetAsync(HttpExtensions.ListUri("/vol"), Ct))
        {
            listed.EnsureSuccessStatusCode();
            var items = (await listed.JsonAsync(Ct)).GetProperty("items").EnumerateArray().ToList();
            items.Should().HaveCount(5);
            items.Single(item => item.GetProperty("name").GetString() == "f2.bin")
                .GetProperty("integrity").GetString().Should().Be("hash-mismatch");
            items.Where(item => item.GetProperty("name").GetString() != "f2.bin")
                .Should().OnlyContain(item => item.GetProperty("integrity").GetString() == "ok");
        }

        // 6. And GET /v1/status counts it.
        var counts = await IntegrityCountsAsync(client);
        counts.GetProperty("hashMismatch").GetInt32().Should().Be(1);
        counts.GetProperty("ok").GetInt32().Should().Be(4);
        counts.GetProperty("missing").GetInt32().Should().Be(0);

        // 7. An object that is simply gone is `missing` — and the metadata level DOES catch that one.
        File.Delete(ObjectPath(Vanished));
        await ScrubAsync(client, "metadata");
        (await IntegrityOfAsync(client, Vanished)).Should().Be("missing");
        (await IntegrityCountsAsync(client)).GetProperty("missing").GetInt32().Should().Be(1);

        // ...and that cheap pass does NOT quietly undo the expensive one. It could only re-confirm existence
        // and length, which says nothing about the bytes, so the corrupted file is still `hash-mismatch` and
        // still on the issue list — remediation is manual (FS §8.2), so the finding has to outlive the sweep.
        (await IntegrityOfAsync(client, Corrupted)).Should().Be("hash-mismatch");
        var afterCheapSweep = await IntegrityCountsAsync(client);
        afterCheapSweep.GetProperty("hashMismatch").GetInt32().Should().Be(1);
        afterCheapSweep.GetProperty("missing").GetInt32().Should().Be(1);

        var stillListed = (await IssuesAsync(client)).GetProperty("items").EnumerateArray().ToList();
        stillListed.Should().HaveCount(2, "the corruption and the vanished object");
        stillListed.Single(row => row.GetProperty("verifyStatus").GetString() == "hash-mismatch")
            .GetProperty("verifyDetail").GetString().Should().EndWith("(size only re-check)");

        // 8. Through all three scrubs, not one byte at the provider was written, moved or removed.
        (await File.ReadAllBytesAsync(file, Ct)).Should().Equal(onDisk, "a scrub reports damage, it never repairs it");
        foreach (var (path, content) in payloads.Where(p => p.Key is not (Corrupted or Vanished)))
        {
            (await File.ReadAllBytesAsync(ObjectPath(path), Ct)).Should().Equal(content);
        }
    }
}

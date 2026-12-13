using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Client;

namespace Psps.Server.Tests.Live;

/// <summary>M7's headline acceptance (IP M7, FS §20): a 2 GiB resumable upload to a real Google Drive
/// account survives a forced server restart after 30 % of its parts and completes with a matching SHA-256.
/// Only a live account can prove it — the restart is what turns Drive's session URI, the byte offset and the
/// index row into the only things that carry the upload, and a fake provider would be proving the index
/// rather than the protocol.
///
/// <para>Runs only when <c>PSPS_LIVE_GDRIVE_CONFIG</c> holds the gdrive adapter config as JSON — the same
/// object <see cref="Psps.Adapters.Live"/>'s contract suite uses, and the same object
/// <c>POST /v1/partitions</c> takes (<c>clientId</c>, <c>clientSecret</c>, <c>refreshToken</c>, optional
/// <c>rootFolderId</c> and <c>accountEmail</c>). Without it the fact skips, so it is safe wherever the rest
/// of the suite runs; it also carries <c>[Trait("Category","Live")]</c> so a run can exclude it outright.</para>
///
/// <para>Run it with, e.g.:
/// <c>PSPS_LIVE_GDRIVE_CONFIG='{"clientId":"...","clientSecret":"...","refreshToken":"1//0a..."}'
/// dotnet test tests/Psps.Server.Tests -- --filter-trait Category=Live</c>. It moves 2 GiB to Google and
/// back, so expect it to take as long as the upstream link needs; the object is deleted afterwards.</para></summary>
[Trait("Category", "Live")]
public sealed class GdriveRestartResumeTests
{
    private const string ConfigVariable = "PSPS_LIVE_GDRIVE_CONFIG";

    private const int PartSize = 32 * 1024 * 1024;
    private const long FileSize = 2L * 1024 * 1024 * 1024;
    private const int TotalParts = (int)(FileSize / PartSize);

    /// <summary>Where the server is restarted: strictly more than 30 % of the parts are on Drive by then,
    /// and strictly fewer than all of them, so the resume has real work left to do.</summary>
    private const int RestartAfterPart = 20;

    /// <summary>Two gigabytes take a while to reach Google; the default 100 s client timeout would end the
    /// test rather than the upload.</summary>
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromMinutes(30);

    [Fact]
    public async Task A_2_GiB_upload_survives_a_restart_after_30_percent_and_completes_with_a_matching_sha256()
    {
        var ct = TestContext.Current.CancellationToken;
        var config = RequireConfig();

        RestartAfterPart.Should().BeGreaterThan(TotalParts * 30 / 100, "the restart has to land past the 30 % the acceptance criterion names");
        RestartAfterPart.Should().BeLessThan(TotalParts);

        var expectedSha256 = WholeFileSha256();
        var remotePath = "/vol/gdrive-restart-" + Guid.NewGuid().ToString("N") + ".bin";

        await using var factory = await PspsFactory.CreateAsync(options =>
        {
            options.UseKestrel = true;
            options.CreateDefaultPartition = false;
            options.ExtraConfig["Upload:PartSize"] = PartSize.ToString(CultureInfo.InvariantCulture);
        });

        using (var http = CreateHttp(factory))
        {
            await new PspsClient(http).AddPartitionAsync(
                new PartitionCreateModel("gdrive-live", "gdrive", Root: null, config, Tags: null, Priority: null),
                ct);
        }

        // The try starts here, before the first part goes out, so a failure on either side of the restart
        // still cleans up after itself.
        try
        {
            string uploadId;

            using (var http = CreateHttp(factory))
            {
                var client = new PspsClient(http);
                var begun = await client.BeginUploadAsync(new BeginUploadModel(remotePath, FileSize), ct);
                begun.PartSize.Should().Be(PartSize, "the session must honour the configured part size, or the part numbering below is wrong");

                uploadId = begun.UploadId;
                var nextPart = begun.NextPart;
                nextPart.Should().Be(1);

                for (; nextPart <= RestartAfterPart; nextPart++)
                {
                    using var part = PartStream(nextPart);
                    (await client.UploadPartAsync(uploadId, nextPart, part, PartSize, ct)).NextPart.Should().Be(nextPart + 1);
                }
            }

            // The forced restart: the process that held the session object in memory is gone, so the resumed
            // upload has nothing but the index row and Drive's own idea of where the object ends.
            await factory.RestartAsync();

            using var resumed = CreateHttp(factory);
            var client2 = new PspsClient(resumed);

            var status = await client2.GetUploadAsync(uploadId, ct);
            status.NextPart.Should().Be(RestartAfterPart + 1, "the session must come back pointing at the part after the last committed one");
            status.BytesReceived.Should().Be((long)RestartAfterPart * PartSize);
            status.DeclaredSize.Should().Be(FileSize);

            for (var part = status.NextPart; part <= TotalParts; part++)
            {
                using var content = PartStream(part);
                await client2.UploadPartAsync(uploadId, part, content, PartSize, ct);
            }

            var completed = await client2.CompleteUploadAsync(uploadId, sha256: null, ct);
            completed.Node.Size.Should().Be(FileSize);

            var stat = await client2.StatAsync(remotePath, ct);
            stat.Size.Should().Be(FileSize);
            stat.Sha256.Should().Be(expectedSha256, "the bytes that survived the restart must hash to the same object");
            stat.Partition!.Name.Should().Be("gdrive-live");
        }
        finally
        {
            await DeleteIfPresentAsync(factory, remotePath);
        }
    }

    /// <summary>Removes the object the fact uploaded, tolerating "it was never committed". Anything the
    /// upload failed at leaves no node at <paramref name="path"/>, and a delete that threw <c>404</c> here
    /// would surface INSTEAD of the assertion failure that brought us into the <c>finally</c> — hiding the
    /// very thing the run was for. Every other status still throws: a cleanup that silently fails would leave
    /// 2 GiB in the operator's Drive with nothing said about it.</summary>
    private static async Task DeleteIfPresentAsync(PspsFactory factory, string path)
    {
        using var http = CreateHttp(factory);

        try
        {
            await new PspsClient(http).DeleteAsync(path, recursive: false, permanent: true, CancellationToken.None);
        }
        catch (PspsApiException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            // Nothing was committed, so there is nothing to clean up.
        }
    }

    private static HttpClient CreateHttp(PspsFactory factory)
    {
        var http = factory.CreateClient();
        http.Timeout = ClientTimeout;
        return http;
    }

    /// <summary>One part's bytes, derived from its number alone, so the same part can be produced again
    /// after the restart without a 2 GiB file on disk or in memory.</summary>
    private static MemoryStream PartStream(int partNumber) => new(PartBytes(partNumber), writable: false);

    private static byte[] PartBytes(int partNumber)
    {
        var bytes = new byte[PartSize];
        new Random(20260913 + partNumber).NextBytes(bytes);
        return bytes;
    }

    /// <summary>The SHA-256 of the whole object, computed part by part in order — the same order the server
    /// hashes the forwarded bytes in (DS §6.2) — so one 32 MiB buffer is all this ever holds.</summary>
    private static string WholeFileSha256()
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        for (var part = 1; part <= TotalParts; part++)
        {
            hash.AppendData(PartBytes(part));
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static JsonObject RequireConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            Assert.Skip($"{ConfigVariable} not set");
        }

        return JsonNode.Parse(raw!) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the gdrive adapter config shape.");
    }
}

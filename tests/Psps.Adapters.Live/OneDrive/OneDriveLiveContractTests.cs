using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Adapters.Contract;
using Psps.Adapters.OneDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Adapters.Live.OneDrive;

/// <summary>The whole adapter contract run against a real OneDrive (or SharePoint document library), plus
/// the facts that only a live account can settle: which hash Graph really reports for the drive type, the
/// 320 KiB fragment protocol end to end (including the adopted-completion path an exact multiple takes), and
/// the quota <c>GET /me/drive</c> reports.
///
/// <para>Runs only when <c>PSPS_LIVE_ONEDRIVE_CONFIG</c> holds the adapter config as JSON — the same object
/// <c>POST /v1/partitions</c> takes for a <c>onedrive</c> partition (<c>clientId</c>, optionally
/// <c>clientSecret</c>, <c>refreshToken</c>, optional <c>driveId</c>/<c>driveType</c>/<c>accountEmail</c>/
/// <c>tenant</c>). Without it every fact skips, so this project stays safe in CI (CLAUDE.md: live provider
/// tests never run there and credentials are never committed). The refresh token comes from the ordinary
/// OAuth flow — <c>psps partition add onedrive</c> against a server holding the OAuth client (a PUBLIC
/// client, ADR-0022 — no secret is normally needed) — and is the only credential ps-ps ever stores.</para>
///
/// <para>Run it with, e.g.:
/// <c>PSPS_LIVE_ONEDRIVE_CONFIG='{"clientId":"11111111-...","refreshToken":"M.C1...","accountEmail":"me@outlook.com"}' dotnet test tests/Psps.Adapters.Live</c>.</para>
///
/// <para>Every fact writes under a per-test prefix (<see cref="StorageAdapterContractTests.UniquePath"/>)
/// below the partition's <c>ps-ps/</c> folder. The provider facts below clean up what they create; the
/// inherited contract facts leave their <c>t-&lt;guid&gt;/</c> folders behind, so delete the <c>ps-ps</c>
/// folder in OneDrive afterwards if the account should end up clean.</para></summary>
public sealed class OneDriveLiveContractTests : StorageAdapterContractTests, IDisposable
{
    private const string ConfigVariable = "PSPS_LIVE_ONEDRIVE_CONFIG";
    private const string RootName = "ps-ps";

    /// <summary>Parsed once for the whole class: the variable cannot change mid-run, and re-parsing it per
    /// fact would repeat the same failure message for every one of them.</summary>
    private static readonly JsonObject? LiveConfig = ReadConfig();

    private OneDriveClient? _rawClient;

    /// <summary>Every fragment but the last must be a multiple of Graph's 320 KiB alignment (DS §7.4).</summary>
    protected override int MinNonFinalPartSize => 320 * 1024;

    /// <summary>Null: a OneDrive partition has no <c>capacityBytes</c> field. The quota is the drive's own,
    /// read from <c>GET /me/drive</c>, and <see cref="Me_drive_reports_quota"/> asserts on that instead.</summary>
    protected override long? ConfiguredCapacityBytes => null;

    public void Dispose() => _rawClient?.Dispose();

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        var config = RequireConfig();
        var partition = new PartitionConfig("p_live", "live", RootName, (JsonObject)config.DeepClone());

        // Through the production factory, so the config parsing, the drive probe and the shared pipeline are
        // all part of what this suite proves.
        return new OneDriveAdapterFactory(new LiveSettings(), NullLoggerFactory.Instance, new RedirectOffHttpClientFactory())
            .CreateAsync(partition, CancellationToken.None);
    }

    protected override async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        var client = RawClient();
        var url = client.PathResource(FullPath(path), "content");

        using var response = await client
            .SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), replayable: true, HttpCompletionOption.ResponseContentRead, CancellationToken.None)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
    }

    // ---- provider facts ----------------------------------------------------

    /// <summary>ADR-0016: the hash kind a OneDrive partition advertises follows the DRIVE, not the object —
    /// <c>quickxor</c> for business/document-library, <c>sha256</c> for personal — and the value a put
    /// records is really Graph's own, not the adapter's running hash echoed back, which is why the raw
    /// <c>GET</c> is asked the same question.</summary>
    [Fact]
    public async Task PutAsync_reports_the_drives_own_hash_kind_matching_what_Graph_reports()
    {
        await using var adapter = await CreateAdapterAsync();
        var expectedKind = ProviderHashKinds.ForCapabilities(adapter.Capabilities);
        expectedKind.Should().BeOneOf(ProviderHashKinds.QuickXor, ProviderHashKinds.Sha256);

        var path = UniquePath("hashed.bin");
        var content = Encoding.UTF8.GetBytes("onedrive reports either quickXorHash or sha256Hash for every file");

        PutResult put;
        using (var body = new MemoryStream(content))
        {
            put = await adapter.PutAsync(path, body, content.Length, new PutOptions(), CancellationToken.None);
        }

        try
        {
            put.ProviderHashKind.Should().Be(expectedKind);
            put.ProviderHash.Should().NotBeNullOrEmpty();

            var raw = await GetRawItemAsync(path, CancellationToken.None);
            var rawHash = expectedKind == ProviderHashKinds.QuickXor ? raw.QuickXorHash : raw.Sha256Hash;
            put.ProviderHash.Should().Be(rawHash);

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat!.ProviderHash.Should().Be(put.ProviderHash);
            stat.ProviderHashKind.Should().Be(expectedKind);
        }
        finally
        {
            await adapter.DeleteAsync(put.Ref, CancellationToken.None);
        }
    }

    /// <summary>The resumable protocol at a size that really does take several fragments: 25 MiB at the
    /// adapter's 10 MiB fragment size is three PUTs, and the part sizes are deliberately NOT multiples of
    /// 320 KiB, so every part leaves a tail for the next one to carry (DS §6.2, §7.4).</summary>
    [Fact]
    public async Task Resumable_upload_of_25_MiB_round_trips()
    {
        const long total = 25L * 1024 * 1024;
        var parts = new[] { (8 * 1024 * 1024) + 1, (8 * 1024 * 1024) + 2, (int)total - (16 * 1024 * 1024) - 3 };
        await RoundTripResumableAsync("resumable-25mib.bin", total, parts);
    }

    /// <summary>A zero-byte object through the resumable path: no fragment at all, just the createUploadSession
    /// and a single empty completion PUT.</summary>
    [Fact]
    public async Task Zero_byte_resumable_upload_completes()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("empty-resumable.bin");
        var session = await adapter.BeginUploadAsync(path, 0, new PutOptions(), CancellationToken.None);

        PutResult result;
        await using (session)
        {
            result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);
        }

        try
        {
            result.Size.Should().Be(0);

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat.Should().NotBeNull();
            stat!.Size.Should().Be(0);
            (await ReadRawAsync(path)).Should().BeEmpty();
        }
        finally
        {
            await adapter.DeleteAsync(result.Ref, CancellationToken.None);
        }
    }

    /// <summary>A total that is an exact multiple of the 320 KiB fragment alignment, in parts that are
    /// multiples of it too: the object then completes ON the last fragment PUT itself (Graph answers
    /// 200/201 with the driveItem instead of 202), and the session ADOPTS that item rather than issuing a
    /// separate completion request. Only OneDrive can confirm this path really exists.</summary>
    [Fact]
    public async Task Resumable_upload_of_an_exact_320_KiB_multiple_round_trips_through_the_adopted_completion()
    {
        const long total = 640L * 1024; // two fragments of 320 KiB, both a multiple of the alignment
        await RoundTripResumableAsync("resumable-aligned-640kib.bin", total, [320 * 1024, 320 * 1024]);
    }

    /// <summary>The health probe and the quota both come from <c>GET /me/drive</c>: the drive itself reports
    /// its usage and its limit, which is why a onedrive partition takes no <c>capacityBytes</c> field.</summary>
    [Fact]
    public async Task Me_drive_reports_quota()
    {
        await using var adapter = await CreateAdapterAsync();

        adapter.Capabilities.Should().HaveFlag(AdapterCapabilities.ReportsQuota);

        var health = await adapter.CheckHealthAsync(CancellationToken.None);
        health.Ok.Should().BeTrue(health.Error);
        health.Quota.Should().NotBeNull();

        var quota = await adapter.GetQuotaAsync(CancellationToken.None);
        quota.UsedBytes.Should().NotBeNull();
        quota.UsedBytes!.Value.Should().BeGreaterThanOrEqualTo(0);

        if (quota.CapacityBytes is { } capacity)
        {
            capacity.Should().BeGreaterThan(0);
            quota.UsedBytes.Value.Should().BeLessThanOrEqualTo(capacity);
        }
    }

    /// <summary>Graph's fragment <c>Content-Range</c> must carry the object's total on every request
    /// (DS §7.4), which an upload of undeclared length can never supply — so <c>BeginUploadAsync</c> refuses
    /// it before a single request goes out, and placement is what keeps such a partition out of the running
    /// for one at all (ADR-0023). No cleanup needed: nothing reaches the provider.</summary>
    [Fact]
    public async Task BeginUploadAsync_refuses_an_unknown_length()
    {
        await using var adapter = await CreateAdapterAsync();

        var act = async () => await adapter.BeginUploadAsync(UniquePath("no-length.bin"), null, new PutOptions(), CancellationToken.None);

        await act.Should().ThrowAsync<StorageNotSupportedException>();
    }

    // ---- helpers -----------------------------------------------------------

    /// <summary>Uploads <paramref name="partSizes"/> through one resumable session, completes it and proves
    /// the stored object byte for byte: the size and provider hash the session reports, and the bytes a raw
    /// download brings back.</summary>
    private async Task RoundTripResumableAsync(string name, long total, int[] partSizes)
    {
        partSizes.Sum(p => (long)p).Should().Be(total, "the declared total must be exactly what the parts carry");

        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath(name);
        var payload = DeterministicBytes((int)total);

        var session = await adapter.BeginUploadAsync(path, total, new PutOptions(), CancellationToken.None);
        PutResult result;
        await using (session)
        {
            var offset = 0;
            for (var i = 0; i < partSizes.Length; i++)
            {
                using var part = new MemoryStream(payload, offset, partSizes[i], writable: false);
                await session.WritePartAsync(i + 1, part, partSizes[i], CancellationToken.None);
                offset += partSizes[i];
            }

            result = await session.CompleteAsync(new CompleteOptions(), CancellationToken.None);
        }

        try
        {
            result.Size.Should().Be(total);
            result.ProviderHash.Should().NotBeNullOrEmpty();

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat.Should().NotBeNull();
            stat!.Size.Should().Be(total);
            stat.ProviderHash.Should().Be(result.ProviderHash);

            var raw = await ReadRawAsync(path);
            raw.Should().NotBeNull();
            raw!.Length.Should().Be((int)total);
            raw.Should().Equal(payload);
        }
        finally
        {
            await adapter.DeleteAsync(result.Ref, CancellationToken.None);
        }
    }

    private static byte[] DeterministicBytes(int count)
    {
        var bytes = new byte[count];
        new Random(20260921).NextBytes(bytes);
        return bytes;
    }

    private static string FullPath(ProviderPath path) => path.IsRoot ? RootName : $"{RootName}/{path.Value}";

    private static JsonObject? ReadConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the onedrive adapter config shape.");
    }

    private static JsonObject RequireConfig()
    {
        if (LiveConfig is null)
        {
            Assert.Skip($"{ConfigVariable} not set");
        }

        // Assert.Skip throws, so this is only ever reached with a config; the suppression is for the
        // compiler, which does not know that.
        return LiveConfig!;
    }

    /// <summary>An authenticated <see cref="OneDriveClient"/> built from the same config the adapter uses,
    /// so the raw reads below go to Graph without passing through anything under test. Auto-redirect stays
    /// ON here (unlike the production client): a plain <see cref="HttpClient"/> drops the <c>Authorization</c>
    /// header itself on a cross-host redirect, which is exactly what the pre-authenticated download URL
    /// needs, and this client only ever does one thing at a time so there is nothing else to coordinate.</summary>
    private OneDriveClient RawClient() =>
        _rawClient ??= new OneDriveClient(OneDriveConfig.Parse(RequireConfig(), new OnedriveOptions()), new HttpClient(), new SystemClock());

    private async Task<GraphItem> GetRawItemAsync(ProviderPath path, CancellationToken ct)
    {
        var client = RawClient();
        var url = client.ItemByPath(FullPath(path)) + "?$select=id,name,size,file";

        using var response = await client
            .SendAsync(() => new HttpRequestMessage(HttpMethod.Get, url), replayable: true, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return GraphJson.ReadItem(body, "read raw item");
    }

    /// <summary>Hands the OneDrive factory's named client the same "redirects off" wiring
    /// <c>PspsServer</c> registers in production (DS §7.4): <c>OneDriveAdapter.OpenReadAsync</c> depends on
    /// seeing the <c>302</c> to follow it by hand.</summary>
    private sealed class RedirectOffHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new HttpClientHandler { AllowAutoRedirect = false });
    }

    /// <summary>The factory reads <c>providers.onedrive.*</c> as the fallback for a partition that names no
    /// OAuth client. A live config always carries its own <c>clientId</c>, so plain defaults are exactly
    /// right here — and a config that forgot one fails with the factory's own message rather than a
    /// stub's.</summary>
    private sealed class LiveSettings : IPspsSettings
    {
        public PspsOptions Current { get; } = new();
    }
}

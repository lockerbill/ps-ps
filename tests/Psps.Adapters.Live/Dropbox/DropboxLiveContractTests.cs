using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Adapters.Contract;
using Psps.Adapters.Dropbox;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Adapters.Live.Dropbox;

/// <summary>The whole adapter contract run against a real Dropbox account, plus the facts that only a live
/// account can settle: that the <c>content_hash</c> a put reports really is what <see cref="DropboxContentHash"/>
/// computes over the same bytes and what <c>get_metadata</c> independently reports, a large resumable
/// round-trip through real <c>upload_session/start|append_v2|finish</c> calls, a zero-byte upload, and the
/// quota <c>users/get_space_usage</c> reports.
///
/// <para>Dropbox's case-insensitivity fact lives in <c>Psps.Server.Tests.Api.DropboxCaseGuardTests</c>
/// instead of here: it runs through the Server harness — a real <c>WebApplicationFactory</c>-hosted server, so
/// the fact is proven at the HTTP layer Core's sibling guard actually sits in front of — either against a real Dropbox partition when <c>PSPS_LIVE_DROPBOX_CONFIG</c> is
/// set, or against a scripted stand-in otherwise; this project has no server to host.</para>
///
/// <para>Runs only when <c>PSPS_LIVE_DROPBOX_CONFIG</c> holds the adapter config as JSON — the same object
/// <c>POST /v1/partitions</c> takes for a <c>dropbox</c> partition (<c>appKey</c>, optionally
/// <c>appSecret</c>, <c>refreshToken</c>, optional <c>accountEmail</c>). Without it every fact skips, so this
/// project stays safe in CI (CLAUDE.md: live provider tests never run there and credentials are never
/// committed). The refresh token comes from the ordinary OAuth flow — <c>psps partition add dropbox</c>
/// against a server holding the OAuth app (a PUBLIC client, ADR-0022 — no secret is normally needed) — and is
/// the only credential ps-ps ever stores.</para>
///
/// <para>Run it with, e.g.:
/// <c>PSPS_LIVE_DROPBOX_CONFIG='{"appKey":"abc123","refreshToken":"...","accountEmail":"me@example.com"}' dotnet test tests/Psps.Adapters.Live</c>.</para>
///
/// <para>Every fact writes under a per-test prefix (<see cref="StorageAdapterContractTests.UniquePath"/>)
/// below the partition's <c>ps-ps/</c> folder and cleans up what it creates; the inherited contract facts
/// leave their <c>t-&lt;guid&gt;/</c> folders behind, so delete the <c>ps-ps</c> folder in Dropbox afterwards
/// if the account should end up clean.</para></summary>
public sealed class DropboxLiveContractTests : StorageAdapterContractTests
{
    private const string ConfigVariable = "PSPS_LIVE_DROPBOX_CONFIG";
    private const string RootName = "ps-ps";

    /// <summary>320 MiB round-trips through several 150 MiB appends (Dropbox's own ceiling per append,
    /// <see cref="DropboxLimits.Default"/>). If the live account is small, re-run with a smaller total and
    /// say so in the report — the fact only needs to prove the multi-append path really works, not any
    /// particular size.</summary>
    private const long LargeResumableTotal = 320L * 1024 * 1024;

    /// <summary>Parsed once for the whole class: the variable cannot change mid-run, and re-parsing it per
    /// fact would repeat the same failure message for every one of them.</summary>
    private static readonly JsonObject? LiveConfig = ReadConfig();

    /// <summary>No alignment requirement (DS §7.5): Dropbox accepts an append of any size up to
    /// <see cref="DropboxLimits.AppendMax"/>, unlike OneDrive's 320 KiB grid.</summary>
    protected override int MinNonFinalPartSize => 0;

    /// <summary>Null: a Dropbox partition has no <c>capacityBytes</c> field. The quota is the account's own,
    /// read from <c>users/get_space_usage</c>, and <see cref="Users_get_space_usage_reports_quota"/> asserts
    /// on that instead.</summary>
    protected override long? ConfiguredCapacityBytes => null;

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        var config = RequireConfig();
        var partition = new PartitionConfig("p_live", "live", RootName, (JsonObject)config.DeepClone());

        // Through the production factory, so the config parsing and the shared pipeline are all part of what
        // this suite proves.
        return new DropboxAdapterFactory(new LiveSettings(), NullLoggerFactory.Instance, new PlainHttpClientFactory())
            .CreateAsync(partition, CancellationToken.None);
    }

    /// <summary>Dropbox answers a missing path on <c>files/download</c> with <c>409 path/not_found</c>, not a
    /// <c>404</c> — the same "409 is an answer, not an outage" shape every Dropbox endpoint uses
    /// (<see cref="DropboxErrors"/>) — so the miss is recognised by the MAPPED exception, not the raw status.</summary>
    protected override async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        using var client = RawClient();

        using var response = await client
            .SendAsync(() => DropboxClient.ContentRequest("files/download", new JsonObject { ["path"] = Api(path) }), replayable: true, HttpCompletionOption.ResponseContentRead, CancellationToken.None)
            .ConfigureAwait(false);

        if (response.IsSuccessStatusCode)
        {
            return await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        var mapped = await DropboxErrors.FromResponseAsync(response, "read raw content", CancellationToken.None).ConfigureAwait(false);
        if (mapped is StorageNotFoundException)
        {
            return null;
        }

        throw mapped;
    }

    // ---- provider facts ----------------------------------------------------

    /// <summary>ADR-0016: the <c>content_hash</c> a put reports must be what <see cref="DropboxContentHash"/>
    /// computes over the same bytes — proving the block-hashing scheme (DS §7.6) really matches Dropbox's own
    /// reference implementation, not just the adapter's idea of it — and must equal what a raw
    /// <c>files/get_metadata</c> independently reports for the same object.</summary>
    [Fact]
    public async Task PutAsync_reports_the_content_hash_matching_both_a_local_computation_and_get_metadata()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("hashed.bin");
        var content = Encoding.UTF8.GetBytes("dropbox reports content_hash: 4 MiB blocks, each SHA-256'd, then SHA-256 of the digests");

        var expectedHash = new DropboxContentHash();
        expectedHash.Append(content);
        var expected = expectedHash.FinishHex();

        PutResult put;
        using (var body = new MemoryStream(content))
        {
            put = await adapter.PutAsync(path, body, content.Length, new PutOptions(), CancellationToken.None);
        }

        try
        {
            put.ProviderHashKind.Should().Be(ProviderHashKinds.Dropbox);
            put.ProviderHash.Should().Be(expected);

            var raw = await GetRawMetadataAsync(path, CancellationToken.None);
            raw.ContentHash.Should().Be(expected);

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat!.ProviderHash.Should().Be(expected);
            stat.ProviderHashKind.Should().Be(ProviderHashKinds.Dropbox);
        }
        finally
        {
            await adapter.DeleteAsync(put.Ref, CancellationToken.None);
        }
    }

    /// <summary>The resumable protocol at a size that really needs several appends: 320 MiB against
    /// <see cref="DropboxLimits.AppendMax"/>'s 150 MiB ceiling is three <c>append_v2</c> calls, with part
    /// sizes deliberately not multiples of anything — Dropbox needs no alignment at all (DS §7.5), unlike
    /// OneDrive's 320 KiB grid. If the live account is too small for 320 MiB, re-run with a smaller total (the
    /// report says which was actually used).</summary>
    [Fact]
    public async Task Resumable_upload_of_320_MiB_round_trips_through_several_appends()
    {
        var parts = new[]
        {
            (100 * 1024 * 1024) + 1,
            (100 * 1024 * 1024) + 2,
            (int)LargeResumableTotal - (200 * 1024 * 1024) - 3,
        };

        await RoundTripResumableAsync("resumable-320mib.bin", LargeResumableTotal, parts);
    }

    /// <summary>A zero-byte object through the resumable path: <c>upload_session/start</c>, no
    /// <c>append_v2</c> at all, and a <c>finish</c> whose commit is the whole object. Dropbox's own
    /// <c>content_hash</c> for zero bytes is SHA-256 of nothing (DS §7.6), which is also what
    /// <see cref="DropboxContentHash"/> produces for an empty append.</summary>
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
            result.ProviderHash.Should().Be(new DropboxContentHash().FinishHex());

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

    /// <summary>The health probe and the quota both come from <c>users/get_space_usage</c>: the account
    /// itself reports its usage and its limit, which is why a dropbox partition takes no
    /// <c>capacityBytes</c> field.</summary>
    [Fact]
    public async Task Users_get_space_usage_reports_quota()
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

    // ---- helpers -------------------------------------------------------------

    /// <summary>Uploads <paramref name="partSizes"/> through one resumable session, completes it and proves
    /// the stored object byte for byte: the size and provider hash the session reports, and the SHA-256 of
    /// what a raw download streams back against the SHA-256 of what was generated.
    ///
    /// <para>Nothing is held whole in memory: each part is a <see cref="GeneratedPart"/> drawn from one seeded
    /// generator and hashed as it is read, and the download is hashed as it streams in. Materialising the
    /// payload and the download as two arrays would hold twice the object size — ~640 MiB for the 320 MiB
    /// fact — for a comparison two digests make just as well.</para></summary>
    private async Task RoundTripResumableAsync(string name, long total, int[] partSizes)
    {
        partSizes.Sum(p => (long)p).Should().Be(total, "the declared total must be exactly what the parts carry");

        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath(name);
        var generator = new Random(20260921);
        using var sent = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var session = await adapter.BeginUploadAsync(path, total, new PutOptions(), CancellationToken.None);
        PutResult result;
        await using (session)
        {
            for (var i = 0; i < partSizes.Length; i++)
            {
                await using var part = new GeneratedPart(generator, partSizes[i], sent);
                await session.WritePartAsync(i + 1, part, partSizes[i], CancellationToken.None);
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

            var (length, sha256) = await HashRawAsync(path, CancellationToken.None);
            length.Should().Be(total);
            sha256.Should().Be(Convert.ToHexStringLower(sent.GetHashAndReset()), "the stored bytes are exactly the generated ones");
        }
        finally
        {
            await adapter.DeleteAsync(result.Ref, CancellationToken.None);
        }
    }

    /// <summary>A raw <c>files/download</c>, streamed rather than buffered: the byte count and SHA-256 of what
    /// Dropbox holds, in constant memory whatever the object's size.</summary>
    private static async Task<(long Length, string Sha256)> HashRawAsync(ProviderPath path, CancellationToken ct)
    {
        using var client = RawClient();
        using var response = await client
            .SendAsync(() => DropboxClient.ContentRequest("files/download", new JsonObject { ["path"] = Api(path) }), replayable: true, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await DropboxErrors.FromResponseAsync(response, "read raw content", ct).ConfigureAwait(false);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[1024 * 1024];
        long length = 0;
        int read;
        while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            length += read;
        }

        return (length, Convert.ToHexStringLower(hash.GetHashAndReset()));
    }

    /// <summary>One part's worth of a deterministic byte sequence: exactly <c>length</c> bytes drawn, in order,
    /// from a generator shared by every part of the upload — deterministic, not zero-filled, so a truncation
    /// that left the provider's stale bytes in place could not pass — and appended to <c>sent</c> as they are
    /// read. Forward-only, like the request bodies Core hands an adapter.</summary>
    private sealed class GeneratedPart(Random generator, long length, IncrementalHash sent) : Stream
    {
        private readonly long _length = length;
        private long _remaining = length;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _length;

        public override long Position
        {
            get => _length - _remaining;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, _remaining);
            if (n == 0)
            {
                return 0;
            }

            var chunk = buffer[..n];
            generator.NextBytes(chunk);
            sent.AppendData(chunk);
            _remaining -= n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromResult(Read(buffer.AsSpan(offset, count)));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string Api(ProviderPath path) => DropboxPaths.ToApiPath(RootName, path);

    private static JsonObject? ReadConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the dropbox adapter config shape.");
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

    /// <summary>A fresh, authenticated <see cref="DropboxClient"/> built from the same config the adapter
    /// uses, so the raw reads below go to Dropbox without passing through anything under test. One per call
    /// (a raw read is one-shot per fact) rather than a shared field, so it never outlives the fact that asked
    /// for it.</summary>
    private static DropboxClient RawClient() =>
        new(DropboxConfig.Parse(RequireConfig(), new DropboxOptions()), new HttpClient(), new SystemClock());

    private async Task<DropboxRawEntry> GetRawMetadataAsync(ProviderPath path, CancellationToken ct)
    {
        using var raw = RawClient();

        using var response = await raw
            .SendAsync(() => DropboxClient.RpcRequest("files/get_metadata", new JsonObject { ["path"] = Api(path) }), replayable: true, HttpCompletionOption.ResponseContentRead, ct)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            throw await DropboxErrors.FromResponseAsync(response, "read raw metadata", ct).ConfigureAwait(false);
        }

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var entry = DropboxJson.ReadMetadata(body, "read raw metadata");
        return new DropboxRawEntry(entry.ContentHash);
    }

    private readonly record struct DropboxRawEntry(string? ContentHash);

    private sealed class PlainHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    /// <summary>The factory reads <c>providers.dropbox.*</c> as the fallback for a partition that names no
    /// OAuth app. A live config always carries its own <c>appKey</c>, so plain defaults are exactly right
    /// here — and a config that forgot one fails with the factory's own message rather than a stub's.</summary>
    private sealed class LiveSettings : IPspsSettings
    {
        public PspsOptions Current { get; } = new();
    }
}

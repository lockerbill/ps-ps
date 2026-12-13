using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Google.Apis.Drive.v3;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Adapters.Contract;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Options;
using Psps.Core.Paths;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace Psps.Adapters.Live.GoogleDrive;

/// <summary>The whole adapter contract run against a real Google Drive account, plus the facts that only a
/// live account can settle: Drive's own <c>md5Checksum</c>, its duplicate names, the folder-id cache after a
/// move, the resumable protocol end to end, and the quota <c>about.get</c> reports.
///
/// <para>Runs only when <c>PSPS_LIVE_GDRIVE_CONFIG</c> holds the adapter config as JSON — the same object
/// <c>POST /v1/partitions</c> takes for a <c>gdrive</c> partition (<c>clientId</c>, <c>clientSecret</c>,
/// <c>refreshToken</c>, optional <c>rootFolderId</c> and <c>accountEmail</c>). Without it every fact skips,
/// so this project stays safe in CI (CLAUDE.md: live provider tests never run there and credentials are
/// never committed). The refresh token comes from the ordinary OAuth flow — <c>psps partition add gdrive</c>
/// against a server holding the OAuth client — and is the only credential ps-ps ever stores.</para>
///
/// <para>Run it with, e.g.:
/// <c>PSPS_LIVE_GDRIVE_CONFIG='{"clientId":"....apps.googleusercontent.com","clientSecret":"...",
/// "refreshToken":"1//0a...","accountEmail":"me@gmail.com"}' dotnet test tests/Psps.Adapters.Live</c>.</para>
///
/// <para>Every fact writes under a per-test prefix (<see cref="StorageAdapterContractTests.UniquePath"/>)
/// below the partition's <c>ps-ps/</c> folder. The provider facts below clean up what they create; the
/// inherited contract facts leave their <c>t-&lt;guid&gt;/</c> folders behind, exactly as the S3 live run
/// does, so delete the <c>ps-ps</c> folder in Drive afterwards if the account should end up clean.</para></summary>
public sealed class GdriveLiveContractTests : StorageAdapterContractTests, IDisposable
{
    private const string ConfigVariable = "PSPS_LIVE_GDRIVE_CONFIG";
    private const string RootName = "ps-ps";

    /// <summary>Parsed once for the whole class: the variable cannot change mid-run, and re-parsing it per
    /// fact would repeat the same failure message for every one of them.</summary>
    private static readonly JsonObject? LiveConfig = ReadConfig();

    private static readonly GoogleDriveRateLimiters Limiters = new();

    private GoogleDriveClient? _rawClient;

    /// <summary>Drive rejects every resumable chunk but the last that is not a multiple of 256 KiB, so the
    /// inherited resumable round-trips pad their leading parts to it. The adapter re-cuts parts on that
    /// boundary itself (<c>ChunkAligner</c>), but a part SMALLER than the alignment would leave the session
    /// carrying everything in its tail and never send a chunk at all — which is not what those facts are
    /// there to measure.</summary>
    protected override int MinNonFinalPartSize => 256 * 1024;

    /// <summary>Null: a Drive partition has no <c>capacityBytes</c> field. The quota is the account's own,
    /// read from <c>about.get</c>, and <see cref="About_get_reports_quota"/> asserts on that instead.</summary>
    protected override long? ConfiguredCapacityBytes => null;

    public void Dispose() => _rawClient?.Dispose();

    protected override Task<IStorageAdapter> CreateAdapterAsync()
    {
        var config = RequireConfig();
        var partition = new PartitionConfig("p_live", "live", RootName, (JsonObject)config.DeepClone());

        // Through the production factory, so the config parsing, the root-name handling and the shared
        // per-client-id limiter are all part of what this suite proves.
        return new GoogleDriveAdapterFactory(new LiveSettings(), NullLoggerFactory.Instance, Limiters)
            .CreateAsync(partition, CancellationToken.None);
    }

    protected override async Task<byte[]?> ReadRawAsync(ProviderPath path)
    {
        var client = RawClient();
        var fileId = await ResolveFileIdAsync(path, CancellationToken.None).ConfigureAwait(false);
        if (fileId is null)
        {
            return null;
        }

        using var response = await client.Http.GetAsync(client.MediaUri(fileId), CancellationToken.None).ConfigureAwait(false);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // ---- provider facts ----------------------------------------------------

    /// <summary>ADR-0016: the provider hash a Drive put records is the <c>md5Checksum</c> that came back in
    /// the upload's own response, named <c>md5</c> — and it is really Drive's value, not the adapter's own
    /// running MD5 echoed back, which is why the raw <c>files.get</c> is asked the same question.</summary>
    [Fact]
    public async Task PutAsync_reports_kind_md5_matching_md5Checksum()
    {
        await using var adapter = await CreateAdapterAsync();
        var path = UniquePath("hashed.bin");
        var content = Encoding.UTF8.GetBytes("google drive reports an md5 for every file it stores");
        var expected = Convert.ToHexStringLower(MD5.HashData(content));

        PutResult put;
        using (var body = new MemoryStream(content))
        {
            put = await adapter.PutAsync(path, body, content.Length, new PutOptions(), CancellationToken.None);
        }

        try
        {
            put.ProviderHashKind.Should().Be("md5");
            put.ProviderHash.Should().Be(expected);
            put.Md5.Should().Be(expected);

            var fileId = await ResolveFileIdAsync(path, CancellationToken.None);
            fileId.Should().NotBeNull();
            var raw = await GetRawFileAsync(fileId!, "id,md5Checksum", CancellationToken.None);
            raw.Md5Checksum.Should().Be(expected);

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat!.ProviderHash.Should().Be(expected);
            stat.ProviderHashKind.Should().Be("md5");
        }
        finally
        {
            await adapter.DeleteAsync(put.Ref, CancellationToken.None);
        }
    }

    /// <summary>Drive allows two files with the same name in one folder — something no other provider ps-ps
    /// speaks to does — so "the object at this path" has to be defined. DS §7.3: the oldest
    /// <c>createdTime</c> wins, for stat and for listing, and the newer one is neither served nor deleted
    /// (FS §7: a rescan reports it as a conflict; nothing here removes it behind the user's back).</summary>
    [Fact]
    public async Task Duplicate_names_resolve_to_the_oldest()
    {
        await using var adapter = await CreateAdapterAsync();
        var folder = UniquePath("duplicates");
        var path = folder.Combine("dup.txt");
        var content = Encoding.UTF8.GetBytes("the original, and the one every read must return");

        PutResult put;
        using (var body = new MemoryStream(content))
        {
            put = await adapter.PutAsync(path, body, content.Length, new PutOptions(), CancellationToken.None);
        }

        var parentId = await ResolveFolderIdAsync(folder, CancellationToken.None);
        parentId.Should().NotBeNull("the put must have created the folder");

        // A second, EMPTY file of the same name, created after the first and outside ps-ps — the shape a
        // user produces by dragging a file into the folder twice.
        var newer = await CreateEmptyFileAsync(parentId!, "dup.txt", CancellationToken.None);

        try
        {
            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat.Should().NotBeNull();
            stat!.Size.Should().Be(content.Length, "the oldest file is the object, not the empty newcomer");

            using var read = await adapter.OpenReadAsync(stat.Ref, null, CancellationToken.None);
            using var buffer = new MemoryStream();
            await read.CopyToAsync(buffer, CancellationToken.None);
            buffer.ToArray().Should().Equal(content);

            var listed = new List<ObjectInfo>();
            await foreach (var entry in adapter.ListAsync(folder, recursive: false, CancellationToken.None))
            {
                listed.Add(entry);
            }

            listed.Where(e => e.Path.Name == "dup.txt").Should().ContainSingle()
                .Which.Size.Should().Be(content.Length, "a listing collapses duplicates the same way stat does");

            (await GetRawFileAsync(newer, "id,trashed", CancellationToken.None)).Trashed.Should()
                .NotBe(true, "nothing in M7 may delete or trash the duplicate it declined to serve");
        }
        finally
        {
            await DeleteRawAsync(newer, CancellationToken.None);
            await adapter.DeleteAsync(put.Ref, CancellationToken.None);
        }
    }

    /// <summary>A move retargets a path the folder-id cache may already hold, and the ids it cached under
    /// the destination answer to a folder that is no longer there (the move cleared the occupant first —
    /// ADR-0021). The cache must forget that subtree, or every later call under the destination would be
    /// addressed to a dead id and the listing below would come back empty.</summary>
    [Fact]
    public async Task Move_invalidates_the_folder_cache()
    {
        await using var adapter = await CreateAdapterAsync();
        var root = UniquePath("move-cache");
        var destination = root.Combine("dst").Combine("box");
        var source = root.Combine("src").Combine("box");

        // Resolving the destination first is what puts the doomed folder's id in the cache.
        await adapter.EnsureFolderAsync(destination, CancellationToken.None);
        await adapter.EnsureFolderAsync(source, CancellationToken.None);

        var content = Encoding.UTF8.GetBytes("carried across by the move");
        using (var body = new MemoryStream(content))
        {
            await adapter.PutAsync(source.Combine("f.txt"), body, content.Length, new PutOptions(), CancellationToken.None);
        }

        var sourceFolder = await adapter.StatAsync(source, CancellationToken.None);
        sourceFolder.Should().NotBeNull();
        sourceFolder!.IsFolder.Should().BeTrue();

        await adapter.MoveAsync(sourceFolder.Ref, destination, CancellationToken.None);

        var listed = new List<ObjectInfo>();
        await foreach (var entry in adapter.ListAsync(destination, recursive: false, CancellationToken.None))
        {
            listed.Add(entry);
        }

        listed.Select(e => e.Path.Name).Should().ContainSingle().Which.Should().Be("f.txt");
        (await ReadRawAsync(destination.Combine("f.txt"))).Should().NotBeNull();
    }

    /// <summary>The resumable protocol at a size that really does take several chunks: 20 MiB at the
    /// adapter's 8 MiB chunk size is three PUTs, and the part sizes are deliberately NOT multiples of
    /// 256 KiB, so every part leaves a tail for the next one to carry (DS §6.2).</summary>
    [Fact]
    public async Task Resumable_upload_of_20_MiB_round_trips()
    {
        const long total = 20L * 1024 * 1024;
        var parts = new[] { (6 * 1024 * 1024) + 1, (6 * 1024 * 1024) + 2, (int)total - (12 * 1024 * 1024) - 3 };
        await RoundTripResumableAsync("resumable-20mib.bin", total, parts);
    }

    /// <summary>A zero-byte object through the resumable path. Drive completes it with
    /// <c>Content-Range: bytes */0</c> and no chunk at all, which is the one completion shape the scripted
    /// tests could only assert against a script of their own making.</summary>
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
            result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData([])));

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

    /// <summary>A total that is an exact multiple of the 256 KiB alignment, in parts that are multiples of
    /// it too: the aligner then carries no tail at all and the final chunk ends exactly on the declared
    /// total, so completion happens on a chunk PUT rather than on a separate zero-length one. The scripted
    /// tests pinned that path against a handler of their own; only Drive can confirm it accepts it.</summary>
    [Fact]
    public async Task Resumable_upload_of_an_exact_256_KiB_multiple_round_trips()
    {
        const long total = 8L * 1024 * 1024;
        await RoundTripResumableAsync("resumable-aligned-8mib.bin", total, [4 * 1024 * 1024, 4 * 1024 * 1024]);
    }

    /// <summary>The health probe and the quota both come from <c>about.get</c>: the account itself reports
    /// its usage and its limit, which is why a gdrive partition takes no <c>capacityBytes</c> field.
    ///
    /// <para><c>storageQuota.limit</c> is absent on an account with no limit (a Workspace plan with pooled or
    /// unlimited storage), and <c>ToQuota</c> passes that absence through as a null capacity — Core's own
    /// answer for "unknown". So the capacity is only asserted when the account reports one; the usage is
    /// asserted always, because every account has one.</para></summary>
    [Fact]
    public async Task About_get_reports_quota()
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

    // ---- helpers -----------------------------------------------------------

    /// <summary>Uploads <paramref name="partSizes"/> through one resumable session, completes it and proves
    /// the stored object byte for byte: the MD5 the session reports, the size Drive stats, and the bytes a
    /// raw download brings back.</summary>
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
            result.Md5.Should().Be(Convert.ToHexStringLower(MD5.HashData(payload)));
            result.ProviderHash.Should().Be(result.Md5);
            result.ProviderHashKind.Should().Be("md5");

            var stat = await adapter.StatAsync(path, CancellationToken.None);
            stat.Should().NotBeNull();
            stat!.Size.Should().Be(total);

            var raw = await ReadRawAsync(path);
            raw.Should().NotBeNull();
            Convert.ToHexStringLower(MD5.HashData(raw!)).Should().Be(result.Md5);
        }
        finally
        {
            await adapter.DeleteAsync(result.Ref, CancellationToken.None);
        }
    }

    private static byte[] DeterministicBytes(int count)
    {
        var bytes = new byte[count];
        new Random(20260913).NextBytes(bytes);
        return bytes;
    }

    private static JsonObject? ReadConfig()
    {
        var raw = Environment.GetEnvironmentVariable(ConfigVariable);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return JsonNode.Parse(raw) as JsonObject
            ?? throw new InvalidOperationException($"{ConfigVariable} must be a JSON object in the gdrive adapter config shape.");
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

    /// <summary>An authenticated <see cref="DriveService"/> built from the same config the adapter uses, so
    /// the raw reads below go to Drive without passing through anything under test.</summary>
    private GoogleDriveClient RawClient() =>
        _rawClient ??= new GoogleDriveClient(GoogleDriveConfig.Parse(RequireConfig(), new GdriveOptions()));

    private string BaseFolderId()
    {
        var config = RequireConfig();
        return config.TryGetPropertyValue("rootFolderId", out var node)
            && node is not null
            && node.GetValueKind() == JsonValueKind.String
            && node.GetValue<string>() is { Length: > 0 } id
                ? id
                : "root";
    }

    private async Task<string?> ResolveFolderIdAsync(ProviderPath folder, CancellationToken ct)
    {
        var current = await FindChildIdAsync(BaseFolderId(), RootName, folderOnly: true, ct).ConfigureAwait(false);

        foreach (var segment in folder.Segments)
        {
            if (current is null)
            {
                return null;
            }

            current = await FindChildIdAsync(current, segment, folderOnly: true, ct).ConfigureAwait(false);
        }

        return current;
    }

    private async Task<string?> ResolveFileIdAsync(ProviderPath path, CancellationToken ct)
    {
        if (path.IsRoot)
        {
            return null;
        }

        var parentId = await ResolveFolderIdAsync(path.Parent, ct).ConfigureAwait(false);
        return parentId is null ? null : await FindChildIdAsync(parentId, path.Name, folderOnly: false, ct).ConfigureAwait(false);
    }

    /// <summary>The oldest child of <paramref name="parentId"/> called <paramref name="name"/>, chosen here
    /// rather than borrowed from the adapter so that the raw reader stays independent of the rule
    /// <see cref="Duplicate_names_resolve_to_the_oldest"/> is testing.</summary>
    private async Task<string?> FindChildIdAsync(string parentId, string name, bool folderOnly, CancellationToken ct)
    {
        var query = $"{Quote(parentId)} in parents and name = {Quote(name)} and trashed = false";
        if (folderOnly)
        {
            query += $" and mimeType = {Quote("application/vnd.google-apps.folder")}";
        }

        var request = RawClient().Service.Files.List();
        request.Q = query;
        request.PageSize = 10;
        request.Fields = "files(id,name,createdTime)";
        request.OrderBy = "createdTime";
        request.SupportsAllDrives = true;
        request.IncludeItemsFromAllDrives = true;

        var response = await request.ExecuteAsync(ct).ConfigureAwait(false);

        return (response.Files ?? [])
            .OrderBy(f => f.CreatedTimeDateTimeOffset ?? DateTimeOffset.MaxValue)
            .ThenBy(f => f.Id, StringComparer.Ordinal)
            .FirstOrDefault()?.Id;
    }

    private async Task<DriveFile> GetRawFileAsync(string fileId, string fields, CancellationToken ct)
    {
        var request = RawClient().Service.Files.Get(fileId);
        request.Fields = fields;
        request.SupportsAllDrives = true;
        return await request.ExecuteAsync(ct).ConfigureAwait(false);
    }

    private async Task<string> CreateEmptyFileAsync(string parentId, string name, CancellationToken ct)
    {
        var request = RawClient().Service.Files.Create(new DriveFile { Name = name, Parents = [parentId] });
        request.Fields = "id";
        request.SupportsAllDrives = true;
        var created = await request.ExecuteAsync(ct).ConfigureAwait(false);
        return created.Id;
    }

    private async Task DeleteRawAsync(string fileId, CancellationToken ct)
    {
        var request = RawClient().Service.Files.Delete(fileId);
        request.SupportsAllDrives = true;
        await request.ExecuteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Drive's query language quotes names in single quotes with backslash escapes.</summary>
    private static string Quote(string value) =>
        "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal) + "'";

    /// <summary>The factory reads <c>providers.gdrive.*</c> as the fallback for a partition that names no
    /// OAuth client. A live config always carries its own pair, so plain defaults are exactly right here —
    /// and a config that forgot one fails with the factory's own message rather than a stub's.</summary>
    private sealed class LiveSettings : IPspsSettings
    {
        public PspsOptions Current { get; } = new();
    }
}

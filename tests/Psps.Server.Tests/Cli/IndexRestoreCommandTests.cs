using System.IO.Compression;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Cli;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Cli;

/// <summary><c>psps index restore</c> (FS §11, §17): the one command that runs an adapter in the CLI's own
/// process, because it exists for the moment when there is no server to ask — the index is gone, and this is
/// how it comes back.
///
/// <para>Everything here therefore runs WITHOUT a server: a partition directory on disk, provider credentials
/// on the command line, and a data directory that does not have an index yet.</para></summary>
public sealed class IndexRestoreCommandTests : IAsyncLifetime
{
    /// <summary>A name from long before any run of this suite, so it is unambiguously the OLDER of the two
    /// and <c>--snapshot</c> has something deterministic to ask for.</summary>
    private const string OldName = "psps-index-20200101T000000Z.db.gz";

    private static readonly byte[] OldContent = "an older index, kept for this test"u8.ToArray();

    private readonly List<string> _scratch = [];
    private PspsFactory _factory = null!;
    private string _newest = "";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _factory = await PspsFactory.CreateAsync();
        await _factory.AddLocalFsPartitionAsync("backup", tags: ["index-backup"]);

        using var client = _factory.CreateClient();
        using var put = await client.PutContentAsync("/vol/one.bin", TestData.RandomBytes(512, seed: 21), ct: Ct);
        put.IsSuccessStatusCode.Should().BeTrue();

        using var response = await client.PostAsync("/v1/index/snapshot", content: null, Ct);
        var id = await JobsHttp.AcceptedJobIdAsync(response, JobKinds.IndexSnapshot, Ct);
        var job = await JobsHttp.WaitForTerminalAsync(client, id, Ct);
        job.GetProperty("status").GetString().Should().Be("succeeded", "the snapshot's error was: {0}", job.GetProperty("error"));
        _newest = job.GetProperty("result").GetProperty("name").GetString()!;

        // A second, older copy put there by hand. Two snapshots taken by the server seconds apart would be a
        // race against the one-second resolution of the name; a fixed 2020 name never is.
        await using var file = File.Create(Path.Combine(IndexPrefixDir, OldName));
        await using var gzip = new GZipStream(file, CompressionLevel.SmallestSize);
        await gzip.WriteAsync(OldContent, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        foreach (var directory in _scratch)
        {
            try
            {
                Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
            {
                // Temp directory tidiness only.
            }
        }
    }

    private string PartitionDir => _factory.PartitionDir("backup");

    private string IndexPrefixDir => Path.Combine(PartitionDir, "ps-ps", IndexPaths.Prefix);

    /// <summary>A data directory with no index in it — the state a restore is for.</summary>
    private string NewDataDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "psps-tests", "cli-restore-" + Ulid.NewString());
        Directory.CreateDirectory(directory);
        _scratch.Add(directory);
        return directory;
    }

    /// <summary>The snapshot's bytes as they would land on disk: what the CLI writes must equal them exactly,
    /// which is a far stronger check than "a file appeared".</summary>
    private async Task<byte[]> UnpackedAsync(string name)
    {
        await using var compressed = File.OpenRead(Path.Combine(IndexPrefixDir, name));
        await using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        using var buffer = new MemoryStream();
        await gzip.CopyToAsync(buffer, Ct);
        return buffer.ToArray();
    }

    /// <summary>A partition directory with no <c>.psps-index/</c> in it at all.</summary>
    private string EmptyPartitionDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "psps-tests", "empty-partition-" + Ulid.NewString());
        Directory.CreateDirectory(directory);
        _scratch.Add(directory);
        return directory;
    }

    private static CliRunner NoServer() => new((_, _) => new HttpClient());

    [Fact]
    public async Task Restore_installs_the_newest_snapshot_and_says_what_happens_next()
    {
        var dataDir = NewDataDir();

        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", dataDir);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain(_newest).And.NotContain(OldName);
        run.Out.Should().Contain("start the server with the same master key");
        run.Out.Should().Contain("psps index rescan");

        var installed = Path.Combine(dataDir, "psps.db");
        File.Exists(installed).Should().BeTrue();
        (await File.ReadAllBytesAsync(installed, Ct)).Should().Equal(await UnpackedAsync(_newest));
    }

    [Fact]
    public async Task Restore_warns_when_the_data_directory_has_no_master_key()
    {
        var dataDir = NewDataDir();

        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", dataDir);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Err.Should().Contain("master.key").And.Contain("PSPS_MASTER_KEY");
    }

    [Fact]
    public async Task List_prints_what_is_there_and_installs_nothing()
    {
        var dataDir = NewDataDir();

        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", dataDir, "--list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain(_newest).And.Contain(OldName);
        File.Exists(Path.Combine(dataDir, "psps.db")).Should().BeFalse();
    }

    [Fact]
    public async Task List_against_an_account_with_no_snapshots_is_not_an_error()
    {
        var dataDir = NewDataDir();

        // An account nobody has ever snapshotted to: `--list` is a question, and "there are none" is a
        // perfectly good answer to it. Only a restore that has nothing to install is a failure.
        var run = await NoServer().RunAsync(
            Ct, "index", "restore", "--from", "localfs", "--path", EmptyPartitionDir(), "--data-dir", dataDir, "--list");

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().NotContain("psps-index-");
        File.Exists(Path.Combine(dataDir, "psps.db")).Should().BeFalse();
    }

    [Fact]
    public async Task A_restore_from_an_account_with_no_snapshots_is_a_not_found()
    {
        var run = await NoServer().RunAsync(
            Ct, "index", "restore", "--from", "localfs", "--path", EmptyPartitionDir(), "--data-dir", NewDataDir());

        run.Exit.Should().Be(ExitCodes.NotFound);
        run.Err.Should().Contain("no index snapshots");
    }

    [Fact]
    public async Task A_named_snapshot_is_the_one_installed()
    {
        var dataDir = NewDataDir();

        var run = await NoServer().RunAsync(
            Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", dataDir, "--snapshot", OldName);

        run.Exit.Should().Be(ExitCodes.Ok, run.Err);
        run.Out.Should().Contain(OldName);
        (await File.ReadAllBytesAsync(Path.Combine(dataDir, "psps.db"), Ct)).Should().Equal(OldContent);
    }

    [Fact]
    public async Task A_snapshot_name_that_is_not_there_is_a_not_found()
    {
        var run = await NoServer().RunAsync(
            Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", NewDataDir(),
            "--snapshot", "psps-index-19990101T000000Z.db.gz");

        run.Exit.Should().Be(ExitCodes.NotFound);
        run.Err.Should().Contain("--list");
    }

    [Fact]
    public async Task An_index_that_is_already_there_is_a_conflict_and_is_left_alone()
    {
        var dataDir = NewDataDir();
        var existing = Path.Combine(dataDir, "psps.db");
        await File.WriteAllTextAsync(existing, "a live index nobody meant to lose", Ct);

        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "localfs", "--path", PartitionDir, "--data-dir", dataDir);

        run.Exit.Should().Be(ExitCodes.Conflict);
        run.Err.Should().Contain("already holds an index");
        (await File.ReadAllTextAsync(existing, Ct)).Should().Be("a live index nobody meant to lose");
    }

    [Fact]
    public async Task Restore_from_localfs_without_a_path_is_a_usage_error()
    {
        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "localfs", "--data-dir", NewDataDir());

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("--path");
    }

    [Fact]
    public async Task Restore_from_s3_hands_the_factory_the_credentials_from_the_command_line()
    {
        var recorder = new RecordingAdapterFactory("s3");
        var cli = NoServer();
        cli.AdapterFactories = [recorder];

        var run = await cli.RunAsync(
            Ct, "index", "restore", "--from", "s3", "--data-dir", NewDataDir(),
            "--endpoint", "https://s3.example.invalid",
            "--bucket", "psps-backups",
            "--access-key", "AKIAEXAMPLE",
            "--secret-key", "shhh",
            "--region", "eu-central-1",
            "--path-style", "false",
            "--root", "backups");

        // Nothing is under the prefix on this fake, so the command reports that and stops — the point is
        // what the factory was handed on the way there.
        run.Exit.Should().Be(ExitCodes.NotFound);
        run.Err.Should().NotContain("shhh", "the CLI never echoes the secret key");

        var config = recorder.Received.Should().ContainSingle().Subject;
        config.Root.Should().Be("backups");
        config.Config["endpoint"]!.GetValue<string>().Should().Be("https://s3.example.invalid");
        config.Config["bucket"]!.GetValue<string>().Should().Be("psps-backups");
        config.Config["accessKeyId"]!.GetValue<string>().Should().Be("AKIAEXAMPLE");
        config.Config["secretAccessKey"]!.GetValue<string>().Should().Be("shhh");
        config.Config["region"]!.GetValue<string>().Should().Be("eu-central-1");
        config.Config["forcePathStyle"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task Restore_from_s3_takes_the_secret_from_the_environment_when_the_flag_is_absent()
    {
        var recorder = new RecordingAdapterFactory("s3");
        var cli = NoServer();
        cli.AdapterFactories = [recorder];
        cli.EnvironmentVariables["PSPS_S3_SECRET_KEY"] = "from-the-environment";

        var run = await cli.RunAsync(
            Ct, "index", "restore", "--from", "s3", "--data-dir", NewDataDir(),
            "--endpoint", "https://s3.example.invalid",
            "--bucket", "psps-backups",
            "--access-key", "AKIAEXAMPLE");

        run.Exit.Should().Be(ExitCodes.NotFound);

        var config = recorder.Received.Should().ContainSingle().Subject;
        config.Config["secretAccessKey"]!.GetValue<string>().Should().Be("from-the-environment");
        config.Config["forcePathStyle"]!.GetValue<bool>().Should().BeTrue("path style is the default every non-AWS endpoint needs");
        config.Root.Should().Be("ps-ps");
    }

    [Fact]
    public async Task Restore_from_s3_without_a_secret_anywhere_is_a_usage_error()
    {
        var cli = NoServer();
        cli.AdapterFactories = [new RecordingAdapterFactory("s3")];

        var run = await cli.RunAsync(
            Ct, "index", "restore", "--from", "s3", "--data-dir", NewDataDir(),
            "--endpoint", "https://s3.example.invalid",
            "--bucket", "psps-backups",
            "--access-key", "AKIAEXAMPLE");

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("--secret-key or PSPS_S3_SECRET_KEY is required");
    }

    [Fact]
    public async Task An_unknown_provider_is_a_usage_error()
    {
        var run = await NoServer().RunAsync(Ct, "index", "restore", "--from", "dropbox", "--data-dir", NewDataDir());

        run.Exit.Should().Be(ExitCodes.Usage);
        run.Err.Should().Contain("invalid --from");
    }

    /// <summary>Stands in for the real provider factory so a test can see the <see cref="PartitionConfig"/>
    /// the command built out of the flags — credentials included, which is the thing that must arrive intact
    /// and must never be printed. The adapter it returns holds nothing.</summary>
    private sealed class RecordingAdapterFactory(string providerKind) : IStorageAdapterFactory
    {
        public List<PartitionConfig> Received { get; } = [];

        public string ProviderKind => providerKind;

        public ConfigSchema ConfigSchema { get; } = new([]);

        public IOAuthFlow? OAuth => null;

        public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
        {
            Received.Add(config);
            return Task.FromResult<IStorageAdapter>(new EmptyAdapter());
        }
    }

    /// <summary>An account with nothing in it: enough for <c>restore</c>, which only ever lists a prefix and
    /// reads one object.</summary>
    private sealed class EmptyAdapter : IStorageAdapter
    {
        public AdapterCapabilities Capabilities => AdapterCapabilities.None;

        public IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct) =>
            AsyncEnumerable.Empty<ObjectInfo>();

        public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) =>
            Task.FromResult<ObjectInfo?>(null);

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => throw new NotSupportedException();

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct) => throw new NotSupportedException();

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

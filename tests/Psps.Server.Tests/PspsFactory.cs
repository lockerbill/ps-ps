using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Psps.Adapters.Contract.Fakes;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Security;
using Psps.Core.Services;
using Psps.Index;
using Psps.Server.Api.Json;
using Psps.Server.Hosting;

namespace Psps.Server.Tests;

/// <summary>Reusable test harness for the real ps-ps server (task-6-brief.md): builds a fresh temp data
/// directory, boots <see cref="PspsServer.BuildApp"/> either on <see cref="TestServer"/> (default) or a real
/// Kestrel listener, bootstraps an admin API key, and optionally creates a <c>local-1</c> LocalFs partition.
/// One instance per test class (see each test class's <c>IAsyncLifetime</c> implementation) — never shared
/// across classes, so no test sees another CLASS's state. Tests within a class DO share it, index included:
/// with dedup on (FS §8.1) two of them uploading identical bytes share one blob, so a test that cares about
/// placement, reference counts or the provider's file list must use a payload of its own.</summary>
public sealed class PspsFactory : IAsyncDisposable
{
    // PSPS_BOOTSTRAP_ADMIN_KEY is unavoidably a real *process* environment variable: StartupInitializer reads
    // it via Environment.GetEnvironmentVariable, not IConfiguration, so it cannot be supplied through the
    // in-memory configuration source used for every other setting here (Server:AllowInsecure, etc.). This
    // gate serialises every PspsFactory start/restart across the whole test run (xUnit can run test classes
    // in parallel) so two factories starting concurrently never stomp each other's bootstrap token, and the
    // variable is restored (cleared, since nothing in this suite ever sets one beforehand) as soon as the
    // value has been read by the one StartupInitializer run that needed it.
    private static readonly SemaphoreSlim EnvGate = new(1, 1);

    private readonly PspsFactoryOptions _options;
    private readonly Dictionary<string, string> _partitionDirs = new(StringComparer.Ordinal);
    private WebApplication? _app;

    /// <summary>This factory's own log capture (see <see cref="Support.CapturingLogSink"/> for why it is not
    /// shared with any other factory). Created before the host exists, so nothing logged during startup is
    /// missed.</summary>
    public Support.CapturingLogSink Logs { get; }

    private PspsFactory(PspsFactoryOptions options, string dataDir, string adminToken)
    {
        _options = options;
        Logs = options.LogSink ?? new Support.CapturingLogSink();
        DataDir = dataDir;
        AdminToken = adminToken;
    }

    /// <summary>The admin-scope bootstrap API key token (<c>psps_...</c>), used by <see cref="CreateClient"/>
    /// when no token is supplied.</summary>
    public string AdminToken { get; }

    /// <summary>The server's temp data directory (index db, master key, appsettings.json if any).</summary>
    public string DataDir { get; }

    /// <summary>The base URL requests are sent to: <c>http://localhost/</c> for TestServer, or the real bound
    /// <c>http://127.0.0.1:&lt;port&gt;/</c> for Kestrel.</summary>
    public string BaseAddress { get; private set; } = "";

    /// <summary>The TCP port Kestrel actually bound, so a caller can build another authority for the same
    /// server — <c>host.docker.internal:&lt;port&gt;</c> for a container, for instance (see
    /// <see cref="PspsFactoryOptions.ListenAllInterfaces"/>). Zero on a TestServer factory, which has no
    /// socket at all.</summary>
    public int PublicPort { get; private set; }

    public static async Task<PspsFactory> CreateAsync(Action<PspsFactoryOptions>? configure = null)
    {
        var options = new PspsFactoryOptions();
        configure?.Invoke(options);

        var dataDir = options.DataDir ?? Path.Combine(Path.GetTempPath(), "psps-tests", Ulid.NewString());
        Directory.CreateDirectory(dataDir);

        var (adminToken, _, _) = ApiKeyFormat.Create();

        var factory = new PspsFactory(options, dataDir, adminToken);
        await factory.StartAsync().ConfigureAwait(false);

        if (options.CreateDefaultPartition)
        {
            await factory.AddLocalFsPartitionAsync("local-1", options.PartitionCapacityBytes).ConfigureAwait(false);
        }

        return factory;
    }

    /// <summary>Stops and disposes the current app, then rebuilds and restarts it over the same
    /// <see cref="DataDir"/> (same options) — the index (partitions, API keys, blobs) survives because it
    /// lives in <c>&lt;DataDir&gt;/psps.db</c>, untouched by this. Used to verify state persists across a
    /// server restart.</summary>
    public async Task RestartAsync()
    {
        await StopAppAsync().ConfigureAwait(false);
        await StartAsync().ConfigureAwait(false);
    }

    /// <summary>Stops the host and leaves everything else — <see cref="DataDir"/> and
    /// <see cref="PartitionsRoot"/> both — where it is. What a restore test needs and
    /// <see cref="DisposeAsync"/> cannot give it: the server has to be gone, and its PROVIDERS have to
    /// survive, because they are where the snapshot is.</summary>
    public Task StopAsync() => StopAppAsync();

    /// <summary>Deletes <see cref="DataDir"/> and nothing else — losing the index the way a restore test
    /// needs it lost, with the provider directories under <see cref="PartitionsRoot"/> untouched. Call
    /// <see cref="StopAsync"/> first.</summary>
    public Task DeleteDataDirAsync() => DeleteDataDirWithRetriesAsync();

    /// <summary>A new <see cref="HttpClient"/> pointed at this server. <paramref name="token"/> null (default)
    /// authenticates as <see cref="AdminToken"/>; an empty string sends no <c>Authorization</c> header at all
    /// (for anonymous/no-auth-header tests); any other value is sent verbatim as the bearer token.</summary>
    public HttpClient CreateClient(string? token = null)
    {
        if (_app is null)
        {
            throw new InvalidOperationException("The factory has not been started.");
        }

        var client = _options.UseKestrel
            ? new HttpClient { BaseAddress = new Uri(BaseAddress) }
            : _app.GetTestServer().CreateClient();

        var effectiveToken = token ?? AdminToken;
        if (!string.IsNullOrEmpty(effectiveToken))
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", effectiveToken);
        }

        return client;
    }

    /// <summary>Sends one request straight into a TestServer factory's pipeline with the
    /// <see cref="Microsoft.AspNetCore.Http.HttpContext"/> shaped by <paramref name="configure"/> first — the
    /// only way to give a request a peer address (<c>Connection.RemoteIpAddress</c>), which an
    /// <see cref="HttpClient"/> over TestServer always leaves null. The returned context is the one the
    /// pipeline ran on, so a test can read what middleware such as <c>UseForwardedHeaders</c> did to its
    /// scheme and peer address as well as the response status.</summary>
    public Task<Microsoft.AspNetCore.Http.HttpContext> SendRawAsync(
        Action<Microsoft.AspNetCore.Http.HttpContext> configure,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(configure);

        if (_app is null || _options.UseKestrel)
        {
            throw new InvalidOperationException("SendRawAsync needs a started TestServer factory.");
        }

        return _app.GetTestServer().SendAsync(configure, ct);
    }

    /// <summary>The running server's DI container, so a test can resolve a real service (inside a scope of
    /// its own) and drive it directly. Used where an HTTP request cannot reach the code under test — a
    /// failure raised after the response has already started, for instance, which by definition never
    /// reaches the client that would otherwise assert on it.</summary>
    public IServiceProvider Services =>
        _app?.Services ?? throw new InvalidOperationException("The factory has not been started.");

    /// <summary>The message handler <see cref="CreateClient"/> sends through, so a test can put its own
    /// <see cref="DelegatingHandler"/> in front of it (counting requests, injecting a failure). The caller
    /// owns the returned handler and must set <c>BaseAddress</c> and the bearer token on whatever
    /// <see cref="HttpClient"/> it builds — forwarding through a second <see cref="HttpClient"/> instead does
    /// not work, because a request message can only be sent once.</summary>
    public HttpMessageHandler CreateHandler()
    {
        if (_app is null)
        {
            throw new InvalidOperationException("The factory has not been started.");
        }

        return _options.UseKestrel ? new HttpClientHandler() : _app.GetTestServer().CreateHandler();
    }

    /// <summary>Where this factory puts the directories backing its LocalFs partitions. Deliberately OUTSIDE
    /// <see cref="DataDir"/>: a restore test deletes the data directory to simulate losing the server, and the
    /// providers' files are exactly what must survive that.</summary>
    public string PartitionsRoot { get; } = Path.Combine(Path.GetTempPath(), "psps-tests", "partitions-" + Ulid.NewString());

    /// <summary>The LocalFs partition's <c>config.path</c> directory (i.e. <c>&lt;PartitionDir&gt;/ps-ps/...</c>
    /// is the provider-side mirror of the virtual tree — FS §5.2, CLAUDE.md "files are stored as-is").</summary>
    public string PartitionDir(string name) =>
        _partitionDirs.TryGetValue(name, out var dir)
            ? dir
            : throw new InvalidOperationException($"'{name}' is not a partition this factory created.");

    /// <summary>Creates a LocalFs partition backed by a fresh temp directory under <see cref="DataDir"/>, via
    /// <c>POST /v1/partitions</c> as admin. Returns the created <c>PartitionJson</c> as a raw
    /// <see cref="JsonElement"/> (contracts.md "REST shapes").</summary>
    public Task<JsonElement> AddLocalFsPartitionAsync(string name, long? capacityBytes = null, IReadOnlyList<string>? tags = null) =>
        AddPartitionAsync(name, "localfs", capacityBytes, tags);

    /// <summary>Creates a partition of any registered provider kind whose config is just a directory —
    /// <c>localfs</c> and the test-only <c>localfs-faulty</c> (see
    /// <see cref="PspsFactoryOptions.RegisterFaultyLocalFs"/>) — backed by a fresh temp directory under
    /// <see cref="DataDir"/>, via <c>POST /v1/partitions</c> as admin.</summary>
    public async Task<JsonElement> AddPartitionAsync(
        string name,
        string provider,
        long? capacityBytes = null,
        IReadOnlyList<string>? tags = null)
    {
        var partitionPath = Path.Combine(PartitionsRoot, name);
        Directory.CreateDirectory(partitionPath);

        var config = new Dictionary<string, object?> { ["path"] = partitionPath };
        if (capacityBytes is not null)
        {
            config["capacityBytes"] = capacityBytes.Value;
        }

        using var client = CreateClient();
        using var response = await client
            .PostAsJsonAsync("/v1/partitions", new { name, provider, config, tags }, PspsJsonOptions.Web)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Failed to create partition '{name}': {response.StatusCode} {body}");
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        _partitionDirs[name] = partitionPath;
        return json;
    }

    /// <summary>Creates an S3 partition from a ready-made adapter config (typically
    /// <c>MinioFixture.Config(capacityBytes)</c>) via <c>POST /v1/partitions</c> as admin. Unlike
    /// <see cref="AddPartitionAsync"/> there is no directory to make: the bucket is the caller's, and the
    /// config is passed through verbatim so a test can also submit a deliberately broken one and assert the
    /// 400. Returns the created <c>PartitionJson</c>, whose <c>config</c> is already redacted (FS §4.1).</summary>
    public async Task<JsonElement> AddS3PartitionAsync(string name, JsonObject config, int? priority = null)
    {
        ArgumentNullException.ThrowIfNull(config);

        using var client = CreateClient();
        using var response = await client
            .PostAsJsonAsync("/v1/partitions", new { name, provider = "s3", config, priority }, PspsJsonOptions.Web)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Failed to create S3 partition '{name}': {response.StatusCode} {body}");
        }

        return await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
    }

    /// <summary>Creates an API key of the given <see cref="ApiScope"/> via <c>POST /v1/auth/keys</c> as admin
    /// and returns the one-time token. <paramref name="scope"/> is mapped to its FS §12.1 wire text
    /// (<c>ro</c>|<c>rw</c>|<c>admin</c>) via <see cref="ScopeText.ToText"/> — the same mapping the server
    /// itself uses — before it goes on the wire.</summary>
    public async Task<string> CreateKeyAsync(ApiScope scope, string? name = null)
    {
        var scopeText = ScopeText.ToText(scope);

        using var client = CreateClient();
        using var response = await client
            .PostAsJsonAsync("/v1/auth/keys", new { name = name ?? $"test-{scopeText}-{Ulid.NewString()}", scope = scopeText }, PspsJsonOptions.Web)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Failed to create a '{scopeText}' key: {response.StatusCode} {body}");
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        return json.GetProperty("token").GetString()!;
    }

    /// <summary>Creates an S3 credential of the given <see cref="ApiScope"/> via <c>POST /v1/auth/s3</c> as
    /// admin and returns the access key id together with the one-time secret access key (FS §12.2), ready to
    /// sign a SigV4 request with. <c>admin</c> is not an S3 scope, so only <c>ro</c>/<c>rw</c> are accepted.</summary>
    public async Task<(string AccessKeyId, string Secret)> CreateS3CredentialAsync(ApiScope scope, string? name = null)
    {
        var scopeText = ScopeText.ToText(scope);

        using var client = CreateClient();
        using var response = await client
            .PostAsJsonAsync("/v1/auth/s3", new { name = name ?? $"test-s3-{scopeText}-{Ulid.NewString()}", scope = scopeText }, PspsJsonOptions.Web)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            throw new InvalidOperationException($"Failed to create a '{scopeText}' S3 credential: {response.StatusCode} {body}");
        }

        var json = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
        return (json.GetProperty("accessKeyId").GetString()!, json.GetProperty("secretAccessKey").GetString()!);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAppAsync().ConfigureAwait(false);
        await DeleteDataDirWithRetriesAsync().ConfigureAwait(false);
        DeleteQuietly(PartitionsRoot);
    }

    private async Task StartAsync()
    {
        await EnvGate.WaitAsync().ConfigureAwait(false);
        var previousBootstrapKey = Environment.GetEnvironmentVariable("PSPS_BOOTSTRAP_ADMIN_KEY");
        var previousRestoreFrom = Environment.GetEnvironmentVariable(IndexRestore.EnvironmentVariable);
        var previousSeed = Environment.GetEnvironmentVariable(SeedPartitions.EnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable("PSPS_BOOTSTRAP_ADMIN_KEY", AdminToken);

            // Read by StartupInitializer off the environment for the same reason (FS §18: environment only),
            // so it is set and cleared under the same gate.
            Environment.SetEnvironmentVariable(IndexRestore.EnvironmentVariable, _options.RestoreFrom);
            Environment.SetEnvironmentVariable(SeedPartitions.EnvironmentVariable, _options.SeedPartitionsJson);

            var listenHost = _options.ListenAllInterfaces ? "0.0.0.0" : "127.0.0.1";
            var args = _options.UseKestrel
                ? new[] { "--dataDir", DataDir, "--urls", $"http://{listenHost}:0" }
                : ["--dataDir", DataDir];

            _app = PspsServer.BuildApp(args, builder =>
            {
                if (!_options.UseKestrel)
                {
                    builder.WebHost.UseTestServer();
                }

                // This factory's own sink, not a shared one — see CapturingLogSink for why that is what
                // keeps two hosts' captures from bleeding into each other.
                builder.Services.AddSingleton<Serilog.Core.ILogEventSink>(Logs);

                if (_options.RegisterFaultyLocalFs)
                {
                    builder.Services.AddSingleton<IStorageAdapterFactory, FaultyLocalFsAdapterFactory>();
                }

                // A test may stop the host while a request is deliberately still in flight (see
                // Acceptance/ReservationRestartTests). The host's default 30-second shutdown timeout would
                // make every such stop wait on a drain that can never finish; 5 seconds keeps StopAsync
                // bounded without truncating the normal, fast shutdown every other test does.
                builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));

                var config = new Dictionary<string, string?>
                {
                    ["Server:AllowInsecure"] = _options.AllowInsecure ? "true" : "false",

                    // Scheduled work is OPT-IN per test. The production defaults are `*/10 * * * *` for the
                    // upload cleanup and `0 4 * * *` for the trash purge, and SchedulerService enqueues on
                    // the first tick that has crossed an occurrence since its baseline — so any test process
                    // alive across a ten-minute wall-clock boundary would enqueue a real `upload-cleanup`
                    // job, which is a full recursive provider listing of every partition and a job row that
                    // a fact asserting on an empty job list does not expect. "At midnight on 1 January" is
                    // far enough off that no test run crosses it; a test that wants a schedule sets its own
                    // through ExtraConfig, which is applied below and wins.
                    ["Upload:CleanupSchedule"] = "0 0 1 1 *",
                    ["Trash:PurgeSchedule"] = "0 0 1 1 *",
                    ["Index:SnapshotSchedule"] = "0 0 1 1 *",
                };

                foreach (var (key, value) in _options.ExtraConfig)
                {
                    config[key] = value;
                }

                builder.Configuration.AddInMemoryCollection(config);

                _options.ConfigureServices?.Invoke(builder.Services);
            });

            try
            {
                await _app.StartAsync().ConfigureAwait(false);
            }
            catch
            {
                // A host that failed to start is still holding the index open; release it so the caller (or
                // the test's own cleanup) can delete the data directory.
                await _app.DisposeAsync().ConfigureAwait(false);
                _app = null;
                throw;
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSPS_BOOTSTRAP_ADMIN_KEY", previousBootstrapKey);
            Environment.SetEnvironmentVariable(IndexRestore.EnvironmentVariable, previousRestoreFrom);
            Environment.SetEnvironmentVariable(SeedPartitions.EnvironmentVariable, previousSeed);
            EnvGate.Release();
        }

        BaseAddress = ResolveBaseAddress();
        await WaitUntilReadyAsync().ConfigureAwait(false);
    }

    private string ResolveBaseAddress()
    {
        if (!_options.UseKestrel)
        {
            PublicPort = 0;
            return _app!.GetTestServer().BaseAddress.ToString();
        }

        var addresses = _app!.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
        var address = addresses?.FirstOrDefault()
            ?? throw new InvalidOperationException("Kestrel did not report a listen address.");

        // With ListenAllInterfaces the reported address is http://0.0.0.0:<port>, which is a bind address
        // and not a destination anything can connect to. Keep BaseAddress on the loopback authority — every
        // in-process caller (S3TestClient, HttpClient) uses it — and expose the port separately for the
        // callers that need another authority for the same listener.
        var uri = new Uri(address);
        PublicPort = uri.Port;
        return new UriBuilder(uri) { Host = "127.0.0.1" }.Uri.ToString();
    }

    /// <summary>Polls <see cref="ReadinessState"/> straight off the DI container rather than making an HTTP
    /// request to <c>/readyz</c>: a factory built with <c>AllowInsecure = false</c> would have every request —
    /// including one to an anonymous endpoint like <c>/readyz</c> — rejected by
    /// <see cref="InsecureTransportMiddleware"/>, which runs before routing ever sees the request, so an HTTP
    /// poll could never observe readiness in that configuration. In practice this resolves on the very first
    /// check: <c>WebApplication.StartAsync</c> already awaits every non-background <c>IHostedService</c>,
    /// including <c>StartupInitializer</c>, before returning.</summary>
    private async Task WaitUntilReadyAsync()
    {
        var readiness = _app!.Services.GetRequiredService<ReadinessState>();
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (!readiness.Ready && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20).ConfigureAwait(false);
        }

        if (!readiness.Ready)
        {
            throw new TimeoutException("The server did not become ready within 10 seconds.");
        }
    }

    private async Task StopAppAsync()
    {
        if (_app is null)
        {
            return;
        }

        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        _app = null;
    }

    private static void DeleteQuietly(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Teardown tidiness only: a temp directory a virus scanner still has open must not fail a run.
        }
    }

    /// <summary>SQLite (via the pooled connection Psps.Index opens) can hold the data directory's files open
    /// for a moment after the host stops; retry the delete instead of failing the whole test class's
    /// teardown.</summary>
    private async Task DeleteDataDirWithRetriesAsync()
    {
        const int maxAttempts = 10;

        // Microsoft.Data.Sqlite pools native connections process-wide by connection string; returning a
        // connection to the pool (what EF Core's DbContext disposal does) does not by itself release the OS
        // file lock on psps.db, which would otherwise make the delete below fail every time on Windows
        // rather than just occasionally.
        //
        // ClearPool, never ClearAllPools: xunit runs test classes in parallel, and ClearAllPools takes the
        // process-wide connection-factory write lock and closes every pooled handle in the process — other
        // factories' live ones included. This clears the pool for THIS data directory's connection string,
        // which is the only one holding this directory open.
        using (var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(DataDir)))
        {
            SqliteConnection.ClearPool(connection);
        }

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(DataDir))
                {
                    Directory.Delete(DataDir, recursive: true);
                }

                return;
            }
            catch (Exception ex) when (attempt < maxAttempts && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(200).ConfigureAwait(false);
            }
        }
    }
}

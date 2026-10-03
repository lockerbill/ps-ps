using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Psps.Adapters.Dropbox;
using Psps.Adapters.GoogleDrive;
using Psps.Adapters.LocalFs;
using Psps.Adapters.OneDrive;
using Psps.Adapters.S3;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Options;
using Psps.Core.Placement;
using Psps.Core.Security;
using Psps.Core.Services;
using Psps.Core.Services.S3Listing;
using Psps.Core.Time;
using Psps.Index;
using Psps.Server.Api.Rest;
using Psps.Server.Api.S3;
using Psps.Server.Api.S3.Auth;
using Psps.Server.Api.S3.Handlers;
using Psps.Server.Hosting;
using Psps.Server.Metrics;
using Psps.Server.Security;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace Psps.Server;

/// <summary>Host wiring for ps-ps (DS §4.1, §10, §12; FS §18). Builds the ASP.NET Core host — configuration,
/// Kestrel, Serilog, DI, authentication/authorization, the middleware pipeline and the REST/OpenAPI endpoints
/// — but never runs it directly; <see cref="RunAsync"/> is the one caller that does.</summary>
public static class PspsServer
{
    /// <summary>Builds (but does not start) the host. <paramref name="configure"/>, when given, runs on the
    /// still-mutable <see cref="WebApplicationBuilder"/> BEFORE <c>Build()</c> — this is how
    /// <c>Psps.Server.Tests</c> installs <c>UseTestServer()</c>.</summary>
    public static WebApplication BuildApp(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(args);

        var builder = WebApplication.CreateBuilder(args);
        var (dataDir, settingsSource) = ConfigureConfiguration(builder, args);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AllowSynchronousIO = false;

            // No `Server: Kestrel` banner (DS §9.4): REST answers without a Server header at all, and the S3
            // surface sets its own `Server: psps` (S3Headers) that nothing then has to compete with.
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = null;
            kestrel.Limits.MinRequestBodyDataRate = new MinDataRate(240, TimeSpan.FromSeconds(30));
        });

        builder.Host.UseSerilog(
            (context, services, loggerConfig) =>
            {
                loggerConfig
                    .MinimumLevel.Information()
                    .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                    // EF Core logs every executed command (with its full SQL) at Information; that is one line per
                    // query on every request, which drowns the server's own log and any test output.
                    .MinimumLevel.Override("Microsoft.EntityFrameworkCore", LogEventLevel.Warning)
                    .Enrich.FromLogContext()
                    .Enrich.With<LogRedactionEnricher>()
                    .Enrich.With<RequestPathRedactionEnricher>()
                    .WriteTo.Console(new CompactJsonFormatter());

                // Nothing registers an ILogEventSink in production, so this loop does nothing there. It is the
                // one seam Psps.Server.Tests has for asserting on what is — and is not — logged: a secrets rule
                // that no test checks is one refactor away from being untrue again (DS §9.4).
                foreach (var sink in services.GetServices<ILogEventSink>())
                {
                    loggerConfig.WriteTo.Sink(sink);
                }
            },
            // preserveStaticLogger: without this, EVERY injected ILogger<T> — not only
            // UseSerilogRequestLogging — resolves through Serilog's process-global Log.Logger dynamically at
            // each call, not through this host's own configured pipeline; ConfigurePipeline's
            // options.Logger fix below covers only the one caller that takes an explicit Logger option.
            // Left at the default (false), a second host built later in the same process reassigns
            // Log.Logger, and every "Served share"/"Created share"/warning line this host logs afterward
            // goes to the wrong sink (or to a host that no longer exists) instead of its own — exactly the
            // failure Psps.Server.Tests.Api.SharePublicEndpointTests.The_access_log_records_neither_the_token_nor_the_password
            // exposed when the whole suite ran and more than one PspsFactory was alive.
            preserveStaticLogger: true);

        ConfigureServices(builder, dataDir, settingsSource);

        configure?.Invoke(builder);

        // After `configure`, so a caller that adds configuration of its own (tests, and any embedding host)
        // is still heard: `server.listen` is the FS §18 setting for what to bind, and without this it was
        // dead config — only the `--urls` switch reached Kestrel.
        ApplyListenFallback(builder);

        var app = builder.Build();

        // The settings provider is built with the configuration, long before the logging stack exists, so it
        // is handed a logger here; a read failure from that earlier window is flushed by the setter.
        settingsSource.Provider.Logger = app.Services
            .GetRequiredService<ILoggerFactory>()
            .CreateLogger<SettingsConfigurationProvider>();

        ConfigurePipeline(app);
        return app;
    }

    public static async Task<int> RunAsync(string[] args, CancellationToken ct = default)
    {
        try
        {
            var app = BuildApp(args);
            await app.RunAsync(ct).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            // UseSerilog is called with preserveStaticLogger: true (see BuildApp), so Log.Logger here is
            // Serilog's silent default, not this process's configured pipeline — Log.Fatal is best-effort at
            // most. The Console.Error write is the one guarantee that a failure, wherever BuildApp got to
            // before it threw, is actually seen.
            Log.Fatal(ex, "ps-ps server failed to start");
            await Console.Error.WriteLineAsync($"ps-ps server failed to start: {ex.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    /// <summary>Configuration precedence, low to high (FS §18): <see cref="PspsOptions"/>' own property
    /// defaults → <c>appsettings.json</c> inside the resolved data directory (optional, never reload-watched)
    /// → environment variables (<c>PSPS_</c> prefix, <c>__</c> for nesting) → command line (<c>--dataDir</c>,
    /// <c>--urls</c>) → the index's <c>settings</c> table (the runtime-tunables, DS §12). The data directory
    /// itself has to be resolved from a first, cmd-line/env-only pass before the <c>appsettings.json</c> source
    /// pointing at it can even be added.
    ///
    /// <para>Returns the settings source so <see cref="ConfigureServices"/> can register its provider as the
    /// <see cref="ISettingsReloader"/> that <c>PATCH /v1/config</c> calls.</para></summary>
    private static (string DataDir, SettingsConfigurationSource SettingsSource) ConfigureConfiguration(WebApplicationBuilder builder, string[] args)
    {
        var switchMappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["--dataDir"] = "DataDir",
            ["--urls"] = "urls",
        };

        var preConfig = new ConfigurationBuilder()
            .AddEnvironmentVariables(prefix: "PSPS_")
            .AddCommandLine(args, switchMappings)
            .Build();

        var dataDir = preConfig["DataDir"] ?? "/data";
        Directory.CreateDirectory(dataDir);

        // WebApplication.CreateBuilder(args) already added its own default sources — appsettings.json from
        // the CONTENT ROOT (not the data dir), an unprefixed AddEnvironmentVariables() (every env var, not
        // just PSPS_*), and AddCommandLine(args) without our switch mappings. None of those are the FS §18
        // precedence this method builds instead, so they are discarded and replaced wholesale rather than
        // layered on top of. This does not undo anything CreateBuilder already read directly off the raw
        // environment at builder-creation time (environment name, content root, etc. — confirmed working via
        // the manual smoke test's "Hosting environment: Production" log line).
        builder.Configuration.Sources.Clear();
        builder.Configuration
            .AddJsonFile(Path.Combine(dataDir, "appsettings.json"), optional: true, reloadOnChange: false)
            .AddEnvironmentVariables(prefix: "PSPS_")
            .AddCommandLine(args, switchMappings);
        builder.Configuration["DataDir"] = dataDir;

        // Last, so a stored override beats appsettings.json and the environment (FS §18). Added after the
        // DataDir write above so that write does not land in this provider's own dictionary, where the first
        // PATCH-triggered reload would drop it again.
        var settingsSource = new SettingsConfigurationSource(dataDir);
        builder.Configuration.Sources.Add(settingsSource);

        return (dataDir, settingsSource);
    }

    /// <summary>Kestrel binds what the <c>urls</c> configuration key says. An explicit <c>--urls</c> (which
    /// <c>psps serve --listen</c> passes only when the user actually gave <c>--listen</c>) always wins;
    /// otherwise <c>server.listen</c> from appsettings/env supplies it, and only if neither is set does the
    /// framework default apply.</summary>
    private static void ApplyListenFallback(WebApplicationBuilder builder)
    {
        if (!string.IsNullOrEmpty(builder.Configuration["urls"]))
        {
            return;
        }

        // ServerOptions.Listen's own default (http://0.0.0.0:8080, FS §18) applies when nothing is
        // configured — the ASP.NET Core default (localhost:5000) is never what a container should bind.
        var listen = builder.Configuration["Server:Listen"];
        builder.Configuration["urls"] = string.IsNullOrEmpty(listen) ? new ServerOptions().Listen : listen;
    }

    /// <summary>Registers everything except the pipeline itself.</summary>
    private static void ConfigureServices(
        WebApplicationBuilder builder,
        string dataDir,
        SettingsConfigurationSource settingsSource)
    {
        // The IConfiguration overload (not the Action<T> one): it also registers a change-token source, which
        // is what makes IOptionsMonitor<PspsOptions> re-bind after PATCH /v1/config reloads the settings
        // provider (DS §12). Swapping it for a lambda would silently freeze runtime settings at startup.
        builder.Services.Configure<PspsOptions>(builder.Configuration);
        builder.Services.AddSingleton<ISettingsReloader>(settingsSource.Provider);
        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase;
            json.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never;
        });

        var masterKey = MasterKey.LoadOrCreate(dataDir, Environment.GetEnvironmentVariable("PSPS_MASTER_KEY"));
        builder.Services.AddSingleton(masterKey);
        builder.Services.AddSingleton<ISecretProtector>(new AesGcmSecretProtector(masterKey));
        // Stateless and parameterised by the PHC string it reads back, so one instance serves every share
        // password check (DS §8.5).
        builder.Services.AddSingleton<IPasswordHasher, Argon2PasswordHasher>();
        builder.Services.AddSingleton<IClock, Psps.Core.Time.SystemClock>();

        // Metrics (DS §13). One registry per host, owned by PrometheusPspsMetrics, which is also Core's
        // IPspsMetrics: AdapterRegistry meters provider calls through it and the upload services count bytes
        // in. The gauges are read from the index on scrape, by the collector.
        builder.Services.AddSingleton<PrometheusPspsMetrics>();
        builder.Services.AddSingleton<IPspsMetrics>(sp => sp.GetRequiredService<PrometheusPspsMetrics>());
        builder.Services.AddSingleton<StateGaugesCollector>();
        builder.Services.AddSingleton<IStorageAdapterFactory, LocalFsAdapterFactory>();
        builder.Services.AddSingleton<IStorageAdapterFactory, S3AdapterFactory>();

        // Drive's request quota is per USER and shared by every partition configured with the same OAuth
        // client, so the token buckets live in one process-wide registry rather than one per adapter
        // (DS §7.3): n partitions on one client must spend one allowance between them, not n.
        builder.Services.AddSingleton<GoogleDriveRateLimiters>();
        builder.Services.AddSingleton<IStorageAdapterFactory, GoogleDriveAdapterFactory>();

        // The OneDrive adapter speaks Graph over a plain HttpClient, so it needs a factory whose handler
        // pool outlives any one adapter (the registry rebuilds an adapter whenever a partition's updated_at
        // moves). Its named client turns automatic redirects OFF on purpose: Graph answers GET …/content
        // with a 302 to a pre-authenticated URL that REFUSES an Authorization header, so the adapter has to
        // see the redirect and follow it itself (DS §7.4).
        //
        // Both provider clients also lift HttpClient's 100 s whole-request timeout. It covers SENDING the
        // body, so a 150 MiB Dropbox upload on a 10 Mbit/s uplink (~126 s) would be cut off — and a
        // body-carrying request is never retried. What bounds a request instead is each client's own ATTEMPT
        // timeout (ResilienceOptions.AttemptTimeout, 100 s): it covers the token fetch and, for a request
        // with no caller body, the send up to the response headers — so a half-open connection fails the
        // attempt (a retryable StorageUnavailableException) and gives its limiter permit back, while an
        // upload's body and a download's stream run for as long as the line needs.
        builder.Services.AddHttpClient();
        builder.Services
            .AddHttpClient(OneDriveAdapterFactory.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IStorageAdapterFactory, OneDriveAdapterFactory>();

        // Dropbox speaks plain HttpClient too (DS §7.5). It never redirects — every body is served by the
        // content host itself — so its named client has automatic redirects off purely so that one arriving
        // anyway is an error rather than a hop the bearer token rides along on.
        builder.Services
            .AddHttpClient(DropboxAdapterFactory.HttpClientName)
            .ConfigureHttpClient(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddSingleton<IStorageAdapterFactory, DropboxAdapterFactory>();
        builder.Services.AddSingleton<IPartitionSecretWriter, ScopedPartitionSecretWriter>();
        builder.Services.AddSingleton<IOpenUploads, ScopedOpenUploads>();
        builder.Services.AddSingleton<IAdapterRegistry, AdapterRegistry>();
        builder.Services.AddSingleton<ReadinessState>();
        builder.Services.AddSingleton<IPspsSettings, MonitorPspsSettings>();

        // The engine is stateless (bar the process-wide glob regex cache) and the rule cache must outlive a
        // request; everything that reads a repository to feed them stays scoped.
        builder.Services.AddSingleton<PlacementEngine>();
        builder.Services.AddSingleton<RuleCache>();

        builder.Services.AddPspsIndex(dataDir);

        // Per-upload serialisation and the part-buffer budget are process-wide state (DS §6.2-6.3), so both
        // are singletons. PartBufferService reads the persisted buffered-bytes sum through a scope of its
        // own: the repository behind it is scoped, and Psps.Core must not reference the DI container.
        builder.Services.AddSingleton<UploadLocks>();

        // DS §8.3: the holder decision of a trash, a reference removal, a restore or a new dedup reference is
        // serialised per blob, process-wide.
        builder.Services.AddSingleton<BlobLocks>();
        builder.Services.AddSingleton(sp => new PartBufferService(
            dataDir,
            sp.GetRequiredService<IPspsSettings>(),
            async ct =>
            {
                await using var scope = sp.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IUploadRepository>().SumBufferedBytesAsync(ct);
            },
            async (uploadId, ct) =>
            {
                await using var scope = sp.CreateAsyncScope();
                return await scope.ServiceProvider.GetRequiredService<IUploadRepository>().GetByIdAsync(uploadId, ct) is not null;
            }));

        // Jobs (DS §8.9). JobService is scoped — every write path asks it about path locks. The signal and
        // the dispatcher are process-wide: the dispatcher tracks the tasks it started, so it must outlive any
        // one request, and it therefore reaches the job table through a scope-per-call repository rather than
        // holding a DbContext of its own.
        builder.Services.AddScoped<CurrentJob>();
        builder.Services.AddScoped<JobService>();
        builder.Services.AddSingleton<JobSignal>();

        // The jobs.maxBytesPerSecond throttle is per PROCESS, not per job: two background transfers at once
        // share one bucket rather than getting the configured rate each.
        builder.Services.AddSingleton(sp => new TransferGovernor(
            sp.GetRequiredService<IPspsSettings>(),
            sp.GetRequiredService<IClock>(),
            (wait, ct) => Task.Delay(wait, ct)));
        builder.Services.AddSingleton(sp => new JobDispatcher(
            () => new ServiceProviderJobScope(sp.GetRequiredService<IServiceScopeFactory>()),
            new ScopedJobRepository(sp.GetRequiredService<IServiceScopeFactory>()),
            JobKinds.Singletons,
            sp.GetRequiredService<IPspsSettings>(),
            sp.GetRequiredService<IClock>(),
            sp.GetRequiredService<ILogger<JobDispatcher>>()));

        // The cron tick is a singleton: it caches its last-tick baseline per entry for the life of the
        // process and only reaches the settings table on the first tick after a start. Both the enqueue and
        // the baseline store go through a scope per call, the same shape PartBufferService uses above.
        builder.Services.AddSingleton(sp => new SchedulerService(
            async (request, ct) =>
            {
                await using var scope = sp.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<JobService>().EnqueueAsync(request, ct);
            },
            sp.GetRequiredService<IPspsSettings>(),
            new ScopedSchedulerBaselineStore(sp.GetRequiredService<IServiceScopeFactory>()),
            sp.GetRequiredService<ILogger<SchedulerService>>()));

        builder.Services.AddScoped<IJobHandler, TrashPurgeJob>();
        builder.Services.AddScoped<IJobHandler, UploadCleanupJob>();
        builder.Services.AddScoped<IJobHandler, FolderDeleteJob>();
        builder.Services.AddScoped<IJobHandler, FolderMoveJob>();
        builder.Services.AddScoped<IJobHandler, FolderCopyJob>();
        builder.Services.AddScoped<IJobHandler, MigrateJob>();
        builder.Services.AddScoped<IJobHandler, DrainJob>();
        builder.Services.AddScoped<IJobHandler, RebalanceJob>();
        builder.Services.AddScoped<IJobHandler, ScrubJob>();
        builder.Services.AddScoped<IJobHandler, IndexSnapshotJob>();
        builder.Services.AddScoped<IJobHandler, RescanJob>();

        builder.Services.AddScoped<BlobService>();
        builder.Services.AddScoped<BlobMigrator>();
        builder.Services.AddScoped<MigrationService>();
        builder.Services.AddScoped<RebalanceService>();
        builder.Services.AddScoped<IntegrityService>();
        builder.Services.AddScoped<RescanService>();

        // The snapshot writes its working gzip inside the data directory, which Psps.Core cannot discover for
        // itself (it has no configuration binding) — so it is handed the same `dataDir` AddPspsIndex got.
        builder.Services.AddScoped(sp => new IndexSnapshotService(
            sp.GetRequiredService<IIndexExporter>(),
            sp.GetRequiredService<IPartitionRepository>(),
            sp.GetRequiredService<IAdapterRegistry>(),
            sp.GetRequiredService<IIndexSnapshotRepository>(),
            sp.GetRequiredService<JobService>(),
            sp.GetRequiredService<IPspsSettings>(),
            sp.GetRequiredService<IClock>(),
            dataDir,
            sp.GetRequiredService<ILogger<IndexSnapshotService>>()));
        builder.Services.AddScoped<TrashService>();
        builder.Services.AddScoped<NamespaceService>();
        builder.Services.AddScoped<UploadPreparer>();
        builder.Services.AddScoped<UploadCommitter>();
        builder.Services.AddScoped<UploadService>();
        builder.Services.AddScoped<UploadSessionService>();
        builder.Services.AddScoped<IUploadSessionAborter>(sp => sp.GetRequiredService<UploadSessionService>());

        // The reuse decision only: BlobService when dedup.mode is "reference", NoDedupPolicy otherwise, read
        // per call because the mode is runtime-tunable (FS §18). Reference REMOVAL is not behind this seam —
        // NamespaceService and UploadCommitter take BlobService directly, since references created while
        // dedup was on must still be honoured after it is switched off.
        builder.Services.AddScoped<IDedupPolicy, DedupPolicySelector>();
        builder.Services.AddScoped<DownloadService>();
        builder.Services.AddScoped<S3KeyLister>();
        builder.Services.AddScoped<PartitionService>();

        // Pending OAuth flows are process-wide and short-lived (DS §7.3): a flow starts on one request and
        // finishes on another, so the store cannot be scoped to either.
        builder.Services.AddSingleton<OAuthStateStore>();
        builder.Services.AddScoped<ApiKeyService>();
        builder.Services.AddScoped<ShareService>();

        // The share password lockout counts across requests and across connections (DS §9.4), so it is one
        // per process — a scoped counter would reset on every guess.
        builder.Services.AddSingleton<ShareLockout>();

        // The share route's per-IP and per-token limits (DS §9.4). Registered as the global limiter; every
        // other route is answered with no limiter at all (see ShareRateLimiting).
        builder.Services.AddShareRateLimiting();
        builder.Services.AddScoped<S3CredentialService>();
        builder.Services.AddScoped<SigV4Verifier>();
        builder.Services.AddScoped<BucketHandlers>();
        builder.Services.AddScoped<ListHandlers>();
        builder.Services.AddScoped<ObjectHandlers>();
        builder.Services.AddScoped<MultipartHandlers>();
        builder.Services.AddScoped<MiscHandlers>();
        builder.Services.AddScoped<S3Router>();
        builder.Services.AddScoped<IRuleStore, RuleStore>();
        builder.Services.AddScoped<PlacementService>();
        builder.Services.AddScoped<ReservationService>();
        builder.Services.AddSingleton<HealthState>();
        builder.Services.AddSingleton<HealthCheckTrigger>();
        builder.Services.AddScoped<HealthService>();
        builder.Services.AddScoped<IHealthProbe>(sp => sp.GetRequiredService<HealthService>());

        // Registration order is start order for IHostedService (DS §4.1 "schedule health checks → ready"):
        // HealthCheckService must not begin sweeping until StartupInitializer's reservation reconciliation
        // (and everything before it) has finished.
        builder.Services.AddHostedService<StartupInitializer>();
        builder.Services.AddHostedService<HealthCheckService>();
        builder.Services.AddHostedService<JobsHostedService>();

        builder.Services
            .AddAuthentication(ApiKeyAuthenticationHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, _ => { });

        builder.Services.AddSingleton<IAuthorizationHandler, ScopeAuthorizationHandler>();
        builder.Services.AddSingleton<IAuthorizationHandler, MetricsAccessHandler>();
        builder.Services.AddSingleton<IAuthorizationMiddlewareResultHandler, ForbiddenResultHandler>();
        builder.Services.AddAuthorization(options => options.AddPspsScopePolicies().AddMetricsPolicy());

        // ExceptionHandlerMiddleware refuses to start unless it has an ExceptionHandlingPath, an
        // ExceptionHandler delegate, or a registered IProblemDetailsService as a fallback — even though our
        // own IExceptionHandler always handles every exception (see PspsExceptionHandler), so that fallback
        // is registered but never actually reached.
        builder.Services.AddExceptionHandler<PspsExceptionHandler>();
        builder.Services.AddProblemDetails();

        builder.Services.AddOpenApi("v1", options =>
        {
            options.AddDocumentTransformer<Psps.Server.OpenApi.PspsOpenApiDocumentTransformer>();
            options.AddOperationTransformer<Psps.Server.OpenApi.BearerSecurityRequirementTransformer>();
        });

        // Bound when the options are first resolved — from the finished configuration, so a source added
        // after this method runs (an embedding host's, a test's) is heard — and never again: the options are
        // a singleton, so forwarded-header processing is RESTART-ONLY (FS §18), unlike the plain-HTTP check,
        // which reads server.trustedProxies live. Only consulted when ConfigurePipeline wires the middleware.
        builder.Services.AddOptions<ForwardedHeadersOptions>().Configure<IConfiguration>((options, configuration) =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;

            // Both lists, not just the proxies: the framework's default networks include 127.0.0.0/8, which
            // would honour a loopback peer's X-Forwarded-* without it ever being configured (FS §12.4).
            options.KnownIPNetworks.Clear();
            options.KnownProxies.Clear();
            foreach (var proxy in TrustedProxies(configuration))
            {
                if (IPAddress.TryParse(proxy, out var ip))
                {
                    // IPv4 form: the middleware maps an IPv4-mapped PEER to IPv4 before matching, but compares a
                    // configured entry verbatim, so a `::ffff:a.b.c.d` entry would otherwise match nothing.
                    options.KnownProxies.Add(InsecureTransportMiddleware.Normalize(ip));
                }
            }
        });
    }

    private static string[] TrustedProxies(IConfiguration configuration) =>
        configuration.GetSection("Server:TrustedProxies").Get<string[]>() ?? [];

    private static void ConfigurePipeline(WebApplication app)
    {
        app.UseMiddleware<RequestIdMiddleware>();

        // Right after request-id, outside everything else that can answer, so every response — REST, S3,
        // health, the 413 envelope, the plain-HTTP refusal, an exception mapped to 500 — carries the global
        // security headers (DS §9.4). The middleware registers an OnStarting callback, so the exception
        // handler's Response.Clear() does not wipe them.
        app.UseMiddleware<SecurityHeadersMiddleware>();

        // Right after request-id (not after the exception handler) so every request is logged exactly once,
        // including ones the insecure-transport check rejects and ones an unhandled exception maps to 500 —
        // UseSerilogRequestLogging wraps the rest of the pipeline and logs on the way out regardless of how
        // it completed. Microsoft.AspNetCore is overridden to Warning above for framework noise, but this
        // middleware logs under its own "Serilog.AspNetCore.RequestLoggingMiddleware" source context, which
        // that override does not touch.
        app.UseSerilogRequestLogging(options =>
        {
            // Left unset, this middleware logs through Serilog's process-global Log.Logger — which, with
            // UseSerilog's preserveStaticLogger: true above, is never assigned to any host's pipeline at all,
            // so every request-completion line would silently go nowhere. Pointing it at THIS host's own
            // logger instead means this host's completion line always reaches this host's own sinks —
            // load-bearing for Psps.Server.Tests, where more than one PspsFactory can be alive at once.
            options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();

            options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
            {
                diagnosticContext.Set("RequestId", httpContext.TraceIdentifier);
                diagnosticContext.Set("AuthPrefix", httpContext.User.FindFirst(PspsClaimTypes.Prefix)?.Value);
                diagnosticContext.Set("ResponseBytes", httpContext.Response.ContentLength);
            };
        });

        // Outside everything that can answer a request — the 413 envelope, the plain-HTTP refusal, the
        // exception handler — so every status a client can see is counted (DS §13). The route label is
        // filled in after routing, below.
        app.UseMiddleware<RequestMetricsMiddleware>();

        // Must sit outside UseExceptionHandler (and everything else) — see the type's doc comment for why
        // the 413 it fills in never reaches PspsExceptionHandler as an exception in the first place.
        app.UseMiddleware<PayloadTooLargeEnvelopeMiddleware>();

        app.UseMiddleware<InsecureTransportMiddleware>();
        app.UseExceptionHandler();

        var trustedProxies = TrustedProxies(app.Configuration);
        if (trustedProxies.Length > 0)
        {
            app.UseForwardedHeaders();

            // Once, at startup: this list is what X-Forwarded-* is honoured from until the next restart. Our
            // own category, not the middleware's: Microsoft.AspNetCore is held at Warning (BuildApp).
            var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Psps.Server.Hosting.ForwardedHeaders");
            log.LogInformation(
                "Forwarded headers are honoured from {TrustedProxyCount} trusted proxies; a change to server.trustedProxies takes effect for them only after a restart",
                trustedProxies.Length);
        }

        // Before routing, and therefore before UseRouting is called explicitly below: a bodyless request has
        // to be labelled while the endpoint is still being chosen, or the route that binds a JSON body will
        // not be a candidate for it at all (see the middleware's own summary).
        app.UseMiddleware<EmptyJsonBodyMiddleware>();

        // Called by hand so that routing happens HERE. Left implicit, WebApplication inserts it ahead of
        // every middleware registered above, which would put endpoint selection before the relabelling.
        app.UseRouting();

        // Right after routing, before anything that can refuse the request (the share limiter's 429, a 401),
        // so those refusals are counted under the route they were aimed at.
        RequestMetricsMiddleware.UseRequestMetricsRouteLabel(app);

        // Between routing and authentication: the limiter has to know which endpoint was chosen (it keys
        // off the share route's marker and its {token} route value), and a flood must be refused before it
        // costs an index read for an API key it may not even have sent.
        app.UseRateLimiter();

        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHealthEndpoints();
        app.MapMetricsEndpoints();
        app.MapStatusEndpoints();
        app.MapFilesEndpoints();
        app.MapFoldersEndpoints();
        app.MapUploadsEndpoints();
        app.MapPartitionsEndpoints();
        app.MapPartitionOAuthEndpoints();
        app.MapAuthKeysEndpoints();
        app.MapAuthS3Endpoints();
        app.MapRulesEndpoints();
        app.MapRebalanceEndpoints();
        app.MapIntegrityEndpoints();
        app.MapIndexEndpoints();
        app.MapConfigEndpoints();
        app.MapJobsEndpoints();
        app.MapTrashEndpoints();
        app.MapShareEndpoints();

        // The public share route is mapped with the rest of the routes and before the S3 catch-all, so
        // `/s/...` is never read as a bucket named "s" (which PathRules reserves for exactly this reason).
        app.MapSharePublicEndpoints();

        // Last of the routes: its catch-all pattern would otherwise be a candidate for every REST path,
        // and anything a REST route does not claim is an S3 request (DS §10.2).
        app.MapS3Endpoints();

        app.MapOpenApi("/openapi/{documentName}.json").AllowAnonymous();
    }
}

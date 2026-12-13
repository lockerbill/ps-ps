using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Options;
using Psps.Core.Security;
using Psps.Core.Services;
using Psps.Core.Time;
using Psps.Index;

namespace Psps.Server.Hosting;

/// <summary>Startup order restricted to what exists so far (DS §4.1): install a snapshot named by
/// <c>PSPS_RESTORE_FROM</c> if there is one and no index yet (FS §11) → apply index migrations → re-read the
/// <c>settings</c> table now that it exists → verify/record the master-key fingerprint (a mismatch fails the
/// host to start, so the process never talks to providers with the wrong key) → assign the instance id once →
/// drop orphaned reservations and recompute <c>reserved_bytes</c> → optionally bootstrap the first admin key
/// from <c>PSPS_BOOTSTRAP_ADMIN_KEY</c> → create the partitions <c>PSPS_SEED_PARTITIONS</c> names that do not
/// exist yet → mark the server ready. The remaining DS §4.1 steps (upload cleanup,
/// requeuing running jobs) arrive with the milestones that introduce them.</summary>
public sealed class StartupInitializer(
    IServiceProvider services,
    MasterKey masterKey,
    ReadinessState readiness,
    ISettingsReloader settingsReloader,
    IPspsSettings settings,
    IClock clock,
    ILogger<StartupInitializer> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // FIRST, before anything opens the database: a restore installs the file the rest of this method
        // then migrates and verifies. PSPS_RESTORE_FROM is read off the environment rather than through
        // IConfiguration because FS §18 makes it environment-only — it is a bootstrap instruction, and the
        // index is the very thing it creates.
        await IndexRestore.ApplyAsync(
            settings.Current.DataDir,
            Environment.GetEnvironmentVariable(IndexRestore.EnvironmentVariable),
            log,
            cancellationToken).ConfigureAwait(false);

        await IndexInitializer.MigrateAsync(services, cancellationToken).ConfigureAwait(false);

        // Configuration is built before the index exists, so on a first start (and on any start that raced
        // its own migrations) the settings provider found no table and loaded nothing. Now that the schema is
        // there, re-read it: without this, stored overrides would only take effect after the next
        // PATCH /v1/config or restart (FS §18, DS §12).
        settingsReloader.Reload();

        await using var scope = services.CreateAsyncScope();
        var schemaMeta = scope.ServiceProvider.GetRequiredService<ISchemaMetaRepository>();

        var existingFingerprint = await schemaMeta.GetAsync(SchemaMetaKeys.MasterKeyFingerprint, cancellationToken).ConfigureAwait(false);
        if (existingFingerprint is null)
        {
            await schemaMeta.SetAsync(SchemaMetaKeys.MasterKeyFingerprint, masterKey.Fingerprint, cancellationToken).ConfigureAwait(false);
        }
        else if (!string.Equals(existingFingerprint, masterKey.Fingerprint, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("master key does not match the index");
        }

        if (await schemaMeta.GetAsync(SchemaMetaKeys.InstanceId, cancellationToken).ConfigureAwait(false) is null)
        {
            await schemaMeta.SetAsync(SchemaMetaKeys.InstanceId, Ulid.NewString(), cancellationToken).ConfigureAwait(false);
        }

        // DS §4.1: drop the reservations no live owner can release any more and rebuild reserved_bytes, before
        // anything can place an upload — a crashed process otherwise leaves partitions looking permanently
        // fuller than they are.
        await scope.ServiceProvider.GetRequiredService<ReservationService>()
            .ReconcileAtStartupAsync(cancellationToken)
            .ConfigureAwait(false);

        await BootstrapAdminKeyAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);

        await SeedPartitionsAsync(scope.ServiceProvider, cancellationToken).ConfigureAwait(false);

        WarnIfShareRateLimitIsGlobal();

        readiness.Ready = true;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>FS §18, DS §9.4: <c>X-Forwarded-*</c> is only honoured for an address in
    /// <c>server.trustedProxies</c>, so with that list empty every request behind a reverse proxy carries the
    /// PROXY's address — and the per-IP share limit (<c>share.rateLimitPerMinute</c>) becomes one budget
    /// shared by every downloader, where one of them can <c>429</c> all the others.
    ///
    /// <para>Announced when <c>server.publicUrl</c> is set, which is the configuration that says clients do
    /// not reach this server directly. A security control that quietly degrades is worth a line in the log
    /// the operator already reads.</para></summary>
    private void WarnIfShareRateLimitIsGlobal()
    {
        var server = settings.Current.Server;
        if (!string.IsNullOrEmpty(server.PublicUrl) && server.TrustedProxies.Count == 0)
        {
            // The URL rides along as a property so the line names WHICH server this is about in a log that
            // may hold several; it is configuration, not a secret, and no redaction rule covers it.
            log.LogWarning(
                "server.publicUrl is set ({PublicUrl}) but server.trustedProxies is empty, so X-Forwarded-For is not honoured: every /s/{{token}} request keys to the proxy's address and share.rateLimitPerMinute becomes one budget for all share traffic (FS §18)",
                server.PublicUrl);
        }
    }

    private async Task BootstrapAdminKeyAsync(IServiceProvider scopedServices, CancellationToken ct)
    {
        var bootstrapToken = Environment.GetEnvironmentVariable("PSPS_BOOTSTRAP_ADMIN_KEY");
        if (string.IsNullOrEmpty(bootstrapToken))
        {
            return;
        }

        var apiKeys = scopedServices.GetRequiredService<IApiKeyRepository>();
        var existing = await apiKeys.GetAllAsync(ct).ConfigureAwait(false);
        if (existing.Count > 0)
        {
            return;
        }

        if (!ApiKeyFormat.TryParse(bootstrapToken, out var prefix))
        {
            log.LogWarning("PSPS_BOOTSTRAP_ADMIN_KEY is set but is not a validly shaped psps API key; ignoring it.");
            return;
        }

        var key = new ApiKey
        {
            Id = Id.New(Id.ApiKey),
            Name = "bootstrap",
            Prefix = prefix,
            Hash = ApiKeyFormat.HashOf(bootstrapToken),
            Scope = ApiScope.Admin,
            CreatedAt = clock.UtcNow,
        };

        await apiKeys.AddAsync(key, ct).ConfigureAwait(false);
    }

    /// <summary><c>PSPS_SEED_PARTITIONS</c> (FS §18): creates each seeded partition whose name is not already a
    /// partition, through <see cref="PartitionService.AddAsync"/> — the same validation, secret encryption and
    /// pre-flight as <c>POST /v1/partitions</c>. Environment-only and read directly, like the bootstrap key.
    ///
    /// <para>The variable stays set for the life of a Compose deployment, so every restart replays it: a seed
    /// whose name exists is skipped with one Information line — even if its config has since changed, because
    /// seeding creates and never edits (edit with <c>PATCH</c>). A seed the add refuses fails startup, naming
    /// the seed: a stack that came up without a partition it was told to create would only fail later,
    /// somewhere less obvious. Nothing here logs a config value; the add's own exception messages are the
    /// ones the REST API returns, which never carry a secret.</para></summary>
    private async Task SeedPartitionsAsync(IServiceProvider scopedServices, CancellationToken ct)
    {
        var json = Environment.GetEnvironmentVariable(SeedPartitions.EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        var seeds = SeedPartitions.Parse(json);
        var repository = scopedServices.GetRequiredService<IPartitionRepository>();
        var partitionService = scopedServices.GetRequiredService<PartitionService>();

        foreach (var seed in seeds)
        {
            if (await repository.GetByNameAsync(seed.Name, ct).ConfigureAwait(false) is { } existing)
            {
                log.LogInformation(
                    "Seed partition {PartitionName} already exists ({PartitionId}); left unchanged",
                    seed.Name,
                    existing.Id);
                continue;
            }

            Partition created;
            try
            {
                created = await partitionService.AddAsync(seed.ToCreate(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"{SeedPartitions.EnvironmentVariable}: seed partition '{seed.Name}' could not be created: {ex.Message}",
                    ex);
            }

            log.LogInformation(
                "Seed partition {PartitionName} created ({PartitionId}, provider {Provider})",
                created.Name,
                created.Id,
                created.Provider);
        }
    }
}

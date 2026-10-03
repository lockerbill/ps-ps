using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Security;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

public sealed partial class PartitionService(
    IPartitionRepository partitions,
    INodeRepository nodes,
    IBlobRepository blobs,
    IAdapterRegistry adapters,
    ISecretProtector protector,
    IUnitOfWork uow,
    IPspsSettings settings,
    IClock clock,
    HealthState healthState,
    IUploadRepository uploads,
    IUploadSessionAborter uploadAborter,
    OAuthStateStore oauthStates,
    IHealthProbe healthProbe,
    JobService jobs,
    ILogger<PartitionService> log)
{
    public async Task<IReadOnlyList<Partition>> ListAsync(CancellationToken ct) =>
        await partitions.GetAllAsync(ct).ConfigureAwait(false);

    public async Task<Partition> GetAsync(string idOrName, CancellationToken ct) =>
        await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

    /// <summary>Validates name uniqueness and config schema, encrypts secret config fields, then runs a
    /// pre-flight (health check, root folder, quota) against a throwaway adapter before persisting. A root
    /// that already holds content is imported by an initial <c>rescan</c> job — unless a <c>drain</c> is
    /// active, in which case the import is skipped with a Warning (FS §4.4) rather than run beside it.</summary>
    public async Task<Partition> AddAsync(PartitionCreate create, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(create);

        if (await partitions.GetByNameAsync(create.Name, ct).ConfigureAwait(false) is not null)
        {
            throw new AlreadyExistsException($"Partition '{create.Name}' already exists.");
        }

        if (!adapters.Factories.TryGetValue(create.Provider, out var factory))
        {
            throw new ValidationException($"Unknown provider '{create.Provider}'.");
        }

        var problems = factory.ConfigSchema.Validate(create.Config);
        if (problems.Count > 0)
        {
            throw new ValidationException(string.Join(" ", problems));
        }

        // Provider rules the schema cannot express (LocalFs: the path must be absolute — M1 residual (c)).
        // Checked before the pre-flight adapter is built so the answer is a 400 naming the field.
        var configProblems = factory.ValidateConfig(create.Config);
        if (configProblems.Count > 0)
        {
            throw new ValidationException(string.Join(" ", configProblems));
        }

        var root = string.IsNullOrEmpty(create.Root) ? "ps-ps" : create.Root;
        var now = clock.UtcNow;
        var partition = new Partition
        {
            Id = Id.New(Id.Partition),
            Name = create.Name,
            Provider = create.Provider,
            Root = root,
            State = PartitionState.Active,
            Tags = create.Tags?.ToList() ?? [],
            Priority = create.Priority ?? 0,
            // FS §4.1: a partition's headroom starts at the placement defaults and is tuned per partition
            // afterwards (PATCH). Read at creation, so a PATCH /v1/config change applies to partitions added
            // after it and leaves existing ones exactly as the user tuned them.
            HeadroomBytes = settings.Placement.DefaultHeadroomBytes,
            HeadroomPercent = settings.Placement.DefaultHeadroomPercent,
            CreatedAt = now,
            UpdatedAt = now,
        };

        // Pre-flight against a throwaway adapter built straight from the (plaintext) submitted config —
        // the persisted, encrypted config only needs to round-trip through the registry later. There is no
        // row yet for a rotated refresh token to be written back to, so a rotation during the pre-flight is
        // captured here and becomes the value the row is created with (ADR-0026): a provider that retires
        // the old token on rotation would otherwise leave the new partition holding a dead one.
        var rootHasContent = false;
        var rotatedDuringPreflight = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var preflightConfig = new PartitionConfig(
            partition.Id,
            partition.Name,
            partition.Root,
            create.Config,
            (field, value, _) => CapturePreflightSecret(rotatedDuringPreflight, factory.ConfigSchema, partition.Name, field, value));
        var adapter = await factory.CreateAsync(preflightConfig, ct).ConfigureAwait(false);
        try
        {
            var health = await adapter.CheckHealthAsync(ct).ConfigureAwait(false);
            if (!health.Ok)
            {
                throw new PartitionUnavailableException(partition.Name, health.Error ?? $"Partition '{partition.Name}' failed its health check.");
            }

            partition.HealthOk = true;
            partition.HealthCheckedAt = clock.UtcNow;

            await adapter.EnsureFolderAsync(ProviderPath.Root, ct).ConfigureAwait(false);
            var quota = await adapter.GetQuotaAsync(ct).ConfigureAwait(false);
            partition.CapacityBytes = quota.CapacityBytes;
            partition.ProviderUsedBytes = quota.UsedBytes;

            rootHasContent = await RootHasContentAsync(adapter, partition.Name, ct).ConfigureAwait(false);
        }
        finally
        {
            await adapter.DisposeAsync().ConfigureAwait(false);
        }

        var finalConfig = create.Config;
        if (!rotatedDuringPreflight.IsEmpty)
        {
            finalConfig = JsonNode.Parse(create.Config.ToJsonString()) as JsonObject ?? [];
            foreach (var (field, value) in rotatedDuringPreflight)
            {
                finalConfig[field] = value;
            }
        }

        partition.ConfigJson = EncryptConfig(finalConfig, factory.ConfigSchema).ToJsonString();

        if (TryReadInteger(create.Config, "capacityBytes", out var capacityOverride))
        {
            partition.CapacityOverrideBytes = capacityOverride;
        }

        await partitions.AddAsync(partition, ct).ConfigureAwait(false);

        // FS §4.2/§4.4: a root that already holds files is imported rather than ignored, and that is an
        // unbounded number of provider round trips — so it is a job, enqueued once the row it names exists.
        if (rootHasContent)
        {
            // The other half of the drain↔rescan exclusion RescanAsync states (FS §11). The add itself is
            // never refused over a drain — a partition may well be added precisely to give the drain
            // somewhere to go — but the partition is `active` from this moment, so placement can hand the
            // drain blobs to write onto it, and a rescan walking it would meet one of them mid-move. The
            // import is therefore skipped, loudly, and FS §4.4 leaves it to the operator's
            // `psps partition rescan` once the drain has finished.
            if (await jobs.FindActiveByKindAsync(JobKinds.Drain, ct).ConfigureAwait(false) is { } drain)
            {
                log.LogWarning(
                    "Partition {PartitionName} ({PartitionId}) was added over a root that already holds content, " +
                    "but job {JobId} ({JobKind}) is active; no initial rescan was started — " +
                    "run `psps partition rescan` once it has finished",
                    partition.Name,
                    partition.Id,
                    drain.Id,
                    JobKinds.Drain);

                return partition;
            }

            var rescan = await jobs.EnqueueAsync(
                new EnqueueJob(JobKinds.Rescan, new RescanParams(partition.Id, false), [partition.Id], []),
                ct).ConfigureAwait(false);

            log.LogInformation(
                "Partition {PartitionName} was added over a root that already holds content; importing it under job {JobId}",
                partition.Name,
                rescan.Id);
        }

        return partition;
    }

    /// <summary>The pre-flight adapter's <see cref="PartitionConfig.PersistSecret"/>: records the newest value
    /// per secret field for <see cref="AddAsync"/> to create the row with. A rotation from one token source is
    /// delivered in order, so the last write is the newest. A field the schema does not mark secret is ignored
    /// (and warned about) rather than let a pre-flight adapter rewrite arbitrary config.</summary>
    private Task CapturePreflightSecret(
        ConcurrentDictionary<string, string> captured,
        ConfigSchema schema,
        string partitionName,
        string field,
        string value)
    {
        if (schema.SecretFieldNames.Contains(field, StringComparer.Ordinal))
        {
            captured[field] = value;
        }
        else
        {
            log.LogWarning(
                "Ignored a write-back of non-secret config field {ConfigField} during the pre-flight of partition {PartitionName}",
                field,
                partitionName);
        }

        return Task.CompletedTask;
    }

    /// <summary>Writes a secret an adapter learned at run time — a rotated OAuth refresh token — into the
    /// partition's stored config (DS §9.1, ADR-0026): encrypted through <see cref="ISecretProtector"/>, ONE
    /// field, one UPDATE, and <c>updated_at</c> untouched so the adapter registry keeps the adapter that
    /// already holds the new value. The write is a compare-and-swap on <paramref name="expectedUpdatedAt"/>,
    /// the <c>updated_at</c> the adapter was built from: <c>false</c> means a PATCH or reauth has committed
    /// since, the stored config is newer than the adapter's, and nothing was written (ADR-0030). Only a field
    /// the provider's schema marks secret (<c>x-secret</c>) may be written this way; any other name is an
    /// <see cref="ArgumentException"/> — this is a write-back channel for credentials, not a back door around
    /// <c>PATCH</c>. Strict: a missing partition is a <see cref="NotFoundException"/>. The best-effort,
    /// log-don't-throw wrapper is the host's <see cref="IPartitionSecretWriter"/>.</summary>
    public async Task<bool> PersistSecretAsync(
        string partitionId,
        DateTimeOffset expectedUpdatedAt,
        string field,
        string value,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionId);
        ArgumentException.ThrowIfNullOrEmpty(field);
        ArgumentException.ThrowIfNullOrEmpty(value);

        var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{partitionId}' not found.");

        if (!adapters.Factories.TryGetValue(partition.Provider, out var factory) ||
            !factory.ConfigSchema.SecretFieldNames.Contains(field, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"'{field}' is not a secret field of provider '{partition.Provider}'; only secret fields are written back.",
                nameof(field));
        }

        return await partitions
            .UpdateConfigFieldAsync(partition.Id, field, protector.Protect(value), expectedUpdatedAt, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Whether the partition root holds anything at all — ONE non-recursive listing, stopped at its
    /// first item. The question is "is this an empty account", and a full walk of a root with a million
    /// objects in it is the rescan's job, not the add's.
    ///
    /// <para>A listing that fails is treated as "empty" and warned about: the health check has already
    /// passed, and refusing to add a partition because its root could not be enumerated would be a worse
    /// answer than adding it and letting an operator run <c>psps partition rescan</c>.</para></summary>
    private async Task<bool> RootHasContentAsync(IStorageAdapter adapter, string partitionName, CancellationToken ct)
    {
        try
        {
            await foreach (var _ in adapter.ListAsync(ProviderPath.Root, recursive: false, ct).ConfigureAwait(false))
            {
                return true;
            }

            return false;
        }
        catch (StorageException ex)
        {
            log.LogWarning(
                ex,
                "Could not list the root of partition {PartitionName} while adding it; no initial rescan was started",
                partitionName);
            return false;
        }
    }

    /// <summary>FS §11: reconciles one partition's provider tree with the index, as a job. Refused with
    /// <see cref="JobConflictException"/> while any job that declares this partition holds path locks on it
    /// (<see cref="JobService.FindLockingJobAsync"/>), and while ANY <c>drain</c> is queued or running.
    ///
    /// <para>The drain rule is not about partition lists: a drain declares only its SOURCE, but it writes
    /// onto the targets it places blobs on, and it holds no locks. A rescan of such a target would meet an
    /// object in the window between the migrator's <c>MoveAsync</c> to the final path and its
    /// compare-and-swap commit, judge it an import conflict, and move it into a trash slot under the commit's
    /// feet — leaving the index pointing at an object that is no longer there and the source deleted. So
    /// <c>drain</c> and <c>rescan</c> are mutually exclusive kinds, whichever partition each one
    /// names.</para></summary>
    public async Task<Job> RescanAsync(string idOrName, bool adoptMissingAsDeleted, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        if (await jobs.FindLockingJobAsync(partition.Id, ct).ConfigureAwait(false) is { } blocker)
        {
            throw new JobConflictException(
                $"Partition '{partition.Name}' is being rewritten by job {blocker.Id} ({blocker.Kind}); rescan once it has finished.");
        }

        if (await jobs.FindActiveByKindAsync(JobKinds.Drain, ct).ConfigureAwait(false) is { } drain)
        {
            throw new JobConflictException(
                $"Job {drain.Id} ({JobKinds.Drain}) is active and writes onto partitions it does not declare; " +
                "rescan once it has finished.");
        }

        var job = await jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Rescan, new RescanParams(partition.Id, adoptMissingAsDeleted), [partition.Id], []),
            ct).ConfigureAwait(false);

        log.LogInformation("Partition {PartitionName} is being rescanned under job {JobId}", partition.Name, job.Id);
        return job;
    }

    /// <summary>Applies the mutable half of a partition (FS §4.1–4.2). Absent fields are left alone; every
    /// present one is validated before anything is written, so a rejected patch changes nothing.
    ///
    /// <para>Only <c>active</c>, <c>readonly</c>, <c>draining</c> and <c>disabled</c> can be set here:
    /// <c>unreachable</c> is health-check territory and never a user's to set (FS §4.2). Setting a state by
    /// hand also drops any remembered <see cref="Partition.PreviousState"/> — the user's choice is now the
    /// state to return to.</para>
    ///
    /// <para><b><c>draining</c> is an operation, not just a value.</b> The state write and the <c>drain</c>
    /// job that empties the partition are enqueued in ONE transaction, so there is no instant in which a
    /// partition is draining with nothing draining it, or a drain job exists for a partition that is not
    /// draining. A partition that is <c>disabled</c> or <c>unreachable</c> cannot be drained at all — the job
    /// would have nothing to read from — and a second request while a drain is queued or running is a
    /// <see cref="JobConflictException"/> from <see cref="JobService.EnqueueAsync"/>, which rolls the state
    /// write back with it. Leaving <c>draining</c> for any other state cancels that job and clears
    /// <see cref="Partition.Drained"/>: the flag means "the drain finished and this partition is empty", and
    /// a partition that is taking writes again is neither.</para>
    ///
    /// <para><see cref="Partition.UpdatedAt"/> always moves, which re-keys the adapter registry's cache entry
    /// for this partition (a fresh adapter is built on the next call). That is wasteful for, say, a priority
    /// change, but it is the one honest signal that the row changed, and rebuilding an adapter is cheap. It
    /// also makes a token write-back from an adapter built before this PATCH a no-op, and the save never
    /// writes <c>config_json</c>, so a write-back that landed after the read is kept (ADR-0030).</para></summary>
    public async Task<PartitionUpdate> UpdateAsync(string idOrName, PartitionPatch patch, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(patch);

        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        if (patch.Name is { } name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ValidationException("'name' must not be empty.");
            }

            if (!string.Equals(name, partition.Name, StringComparison.Ordinal) &&
                await partitions.GetByNameAsync(name, ct).ConfigureAwait(false) is not null)
            {
                throw new AlreadyExistsException($"Partition '{name}' already exists.");
            }
        }

        if (patch.State is { } state && state is not (PartitionState.Active or PartitionState.ReadOnly or PartitionState.Draining or PartitionState.Disabled))
        {
            throw new ValidationException(
                $"'state' must be one of active, readonly, draining, disabled (got '{state.ToString().ToLowerInvariant()}').");
        }

        // The drain job reads every object off the partition, so a partition it cannot read from cannot be
        // drained. Checked before anything is written, so a refused patch changes nothing.
        if (patch.State == PartitionState.Draining && partition.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new ValidationException(
                $"Partition '{partition.Name}' is {partition.State.ToString().ToLowerInvariant()}; drain needs a reachable partition.");
        }

        // The other half of the exclusion RescanAsync states (FS §11): a drain writes onto the partitions it
        // places blobs on, which it never declares and holds no locks over, so it must not start while a
        // rescan is walking one of them. Refused here, before a single field is touched.
        if (patch.State == PartitionState.Draining
            && await jobs.FindActiveByKindAsync(JobKinds.Rescan, ct).ConfigureAwait(false) is { } activeRescan)
        {
            throw new JobConflictException(
                $"Job {activeRescan.Id} ({JobKinds.Rescan}) is active; drain once it has finished.");
        }

        if (patch.Tags is { } tags)
        {
            foreach (var tag in tags)
            {
                if (!IsValidTag(tag))
                {
                    throw new ValidationException($"tag '{tag}' is invalid: use 1-32 characters of a-z, 0-9, '.', '_' or '-', starting with a letter or digit.");
                }
            }
        }

        if (patch.HeadroomBytes is { } headroomBytes && headroomBytes < 0)
        {
            throw new ValidationException("'headroomBytes' must not be negative.");
        }

        if (patch.HeadroomPercent is { } headroomPercent && (headroomPercent < 0 || headroomPercent > 50))
        {
            throw new ValidationException("'headroomPercent' must be between 0 and 50.");
        }

        if (patch.CapacityOverrideBytes is { HasValue: true, Value: { } capacityOverride } && capacityOverride < 0)
        {
            throw new ValidationException("'capacityOverrideBytes' must not be negative.");
        }

        if (patch.Name is { } newName)
        {
            partition.Name = newName;
        }

        var leavingDrain = patch.State is { } leftFor
            && leftFor != PartitionState.Draining
            && partition.State == PartitionState.Draining;

        if (patch.State is { } newState)
        {
            partition.State = newState;
            partition.PreviousState = null;

            // "Drained" says the drain finished and left nothing behind. Any other state is the partition
            // back in service, where the claim is no longer true and would otherwise let a later `remove`
            // read a stale yes.
            if (leavingDrain)
            {
                partition.Drained = false;
            }

            // The operator's own choice of state supersedes whatever the health-check breaker was counting:
            // a stale consecutive-failure count left over from before this PATCH must not silently trip the
            // breaker on the partition's very next (first, post-change) failure.
            healthState.Reset(partition.Id);
        }

        if (patch.Priority is { } priority)
        {
            partition.Priority = priority;
        }

        if (patch.Tags is { } newTags)
        {
            partition.Tags = [.. newTags];
        }

        if (patch.HeadroomBytes is { } newHeadroomBytes)
        {
            partition.HeadroomBytes = newHeadroomBytes;
        }

        if (patch.HeadroomPercent is { } newHeadroomPercent)
        {
            partition.HeadroomPercent = newHeadroomPercent;
        }

        if (patch.CapacityOverrideBytes.HasValue)
        {
            partition.CapacityOverrideBytes = patch.CapacityOverrideBytes.Value;
        }

        partition.UpdatedAt = clock.UtcNow;

        // UpdateAsync deliberately never writes used_bytes/reserved_bytes (see IPartitionRepository), so this
        // cannot roll back a concurrent upload's accounting even though `partition` was read detached.
        if (patch.State != PartitionState.Draining)
        {
            await partitions.UpdateAsync(partition, ct).ConfigureAwait(false);

            if (leavingDrain)
            {
                await CancelActiveDrainAsync(partition.Id, ct).ConfigureAwait(false);
            }

            return new PartitionUpdate(partition, null);
        }

        // One transaction: a JobConflict from the enqueue (a drain is already active, or a rescan started
        // between the check above and here) rolls the state write back with it, so the answer "no" leaves the
        // partition exactly as the caller found it.
        Job? drain = null;
        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                if (await jobs.FindActiveByKindAsync(JobKinds.Rescan, innerCt).ConfigureAwait(false) is { } rescan)
                {
                    throw new JobConflictException(
                        $"Job {rescan.Id} ({JobKinds.Rescan}) is active; drain once it has finished.");
                }

                await partitions.UpdateAsync(partition, innerCt).ConfigureAwait(false);
                drain = await jobs.EnqueueAsync(
                    new EnqueueJob(JobKinds.Drain, new DrainParams(partition.Id), [partition.Id], []),
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        log.LogInformation("Partition {PartitionId} is draining under job {JobId}", partition.Id, drain!.Id);
        return new PartitionUpdate(partition, drain);
    }

    /// <summary>Stops the drain this partition was under, if there still is one. A queued job is cancelled on
    /// the spot and a running one is asked to stop at its next blob (<see cref="JobService.CancelAsync"/>);
    /// either way the drain does not carry on emptying a partition nobody is draining any more. Only jobs
    /// whose parameters name THIS partition are touched — <c>drain</c> is a singleton kind today, but reading
    /// the parameters is what makes that a fact about the row rather than an assumption.</summary>
    private async Task CancelActiveDrainAsync(string partitionId, CancellationToken ct)
    {
        foreach (var status in new[] { JobStatus.Running, JobStatus.Queued })
        {
            var page = await jobs.ListAsync(status, JobKinds.Drain, null, 100, ct).ConfigureAwait(false);
            foreach (var job in page.Items)
            {
                if (!NamesPartition(job, partitionId))
                {
                    continue;
                }

                try
                {
                    await jobs.CancelAsync(job.Id, ct).ConfigureAwait(false);
                }
                catch (ConflictException)
                {
                    // It reached a terminal state between the listing and the cancel; nothing left to stop.
                }
            }
        }
    }

    /// <summary>Whether a <c>drain</c> row's parameters name <paramref name="partitionId"/>. A row whose JSON
    /// cannot be read names nothing, rather than being taken as a reason to cancel somebody else's job.</summary>
    private static bool NamesPartition(Job job, string partitionId)
    {
        try
        {
            return JsonSerializer.Deserialize<DrainParams>(job.ParamsJson) is { } p
                && string.Equals(p.PartitionId, partitionId, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Refuses when the partition still holds blobs — or an in-flight resumable upload session —
    /// unless <paramref name="force"/> is set. FS §4.2: forcing does not delete provider objects — it
    /// abandons the index entries for this partition's blobs, so the files they backed show as missing.
    /// Live sessions ARE torn down properly first, because their <c>uploads</c> row holds a non-deferrable
    /// RESTRICT FK on the partition (DS §3.2) and their temp object and reservation would otherwise be
    /// stranded.
    ///
    /// <para>Trashed nodes are the exception to "missing": they keep <c>state = trashed</c> and their trash
    /// columns (FS §7), because <c>Missing</c> means a LIVE file whose object vanished and flattening a
    /// deleted file to it would drop the row out of the trash listing and the purge job at once. They lose
    /// only their blob link, and with it the ability to be restored.</para></summary>
    public async Task RemoveAsync(string idOrName, bool force, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        var blobCount = await partitions.CountBlobsAsync(partition.Id, ct).ConfigureAwait(false);
        if (blobCount > 0 && !force)
        {
            throw new ConflictException(
                $"Partition '{partition.Name}' still holds {blobCount} blob(s); set it to draining first, or pass force to remove anyway.");
        }

        var sessions = await uploads.ListByPartitionAsync(partition.Id, ct).ConfigureAwait(false);
        if (sessions.Count > 0 && !force)
        {
            throw new ConflictException(
                $"Partition '{partition.Name}' has {sessions.Count} in-flight upload session(s); pass force to remove anyway.");
        }

        foreach (var session in sessions)
        {
            // The full abort path, not a row delete: the provider session, its temporary object, its buffer
            // files and its `upload` reservation all have to go, and only UploadSessionService knows how.
            await uploadAborter.AbortAsync(session.Id, ct).ConfigureAwait(false);
        }

        if (blobCount > 0)
        {
            // Stream every blob on the partition directly (not "every live file that happens to reference
            // one") — a holder node that is trashed or already Missing must still be abandoned cleanly, or
            // its blob row would dangle past the partition's own deletion.
            await foreach (var blob in blobs.StreamByPartitionAsync(partition.Id, ct).ConfigureAwait(false))
            {
                // EVERY node referencing the blob, not just its holder: with dedup on (FS §8.1) a blob can
                // have any number of reference nodes, and `nodes.blob_id -> blobs.id` is a non-deferrable
                // RESTRICT FK — leaving one behind turns the blob delete into a raw constraint violation and
                // strands the partition half-dismantled. All states, because a trashed or already-missing
                // node holds the FK just as firmly as a live one.
                var referencing = await nodes.ListByBlobAsync(blob.Id, ct).ConfigureAwait(false);
                var capturedBlob = blob;

                await uow.RunInTransactionAsync(
                    async innerCt =>
                    {
                        // FK-safe order: every reference is nulled before the blob row goes.
                        foreach (var node in referencing)
                        {
                            node.BlobId = null;
                            node.IsCanonical = false;

                            // A TRASHED node keeps its state and its trash columns (FS §7). `Missing` is for
                            // a LIVE file whose object vanished; flattening a deleted file to it would drop
                            // the row out of the trash listing and out of the purge job at once, stranding
                            // it for ever. What it loses is the blob link — blobs.partition_id is a RESTRICT
                            // FK on the partition being deleted, so the blob row cannot outlive it — and
                            // with it the ability to be restored (TrashService.RestoreAsync then answers
                            // PartitionUnavailable). Purging it stays possible, and is index-only.
                            if (node.State != NodeState.Trashed)
                            {
                                node.State = NodeState.Missing;
                            }

                            await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
                        }

                        await blobs.DeleteAsync(capturedBlob.Id, innerCt).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }
        }

        await partitions.DeleteAsync(partition.Id, ct).ConfigureAwait(false);
        await adapters.InvalidateAsync(partition.Id).ConfigureAwait(false);

        // The partition row is gone; its consecutive-failure count would otherwise sit in HealthState's
        // dictionary forever with nothing left to ever reset it.
        healthState.Reset(partition.Id);
    }

    public JsonObject Redact(Partition p)
    {
        ArgumentNullException.ThrowIfNull(p);

        var config = JsonNode.Parse(p.ConfigJson) as JsonObject ?? [];
        if (!adapters.Factories.TryGetValue(p.Provider, out var factory))
        {
            // No schema to tell secrets from plain fields (a provider that was removed, or a config written
            // by a newer build). Redact EVERYTHING: returning the raw values could hand out a credential,
            // and returning the stored ciphertext ("enc:v1:...") is no better — it is still secret material
            // leaving the process (DS §9.1).
            var redacted = new JsonObject();
            foreach (var (name, _) in config)
            {
                redacted[name] = "***";
            }

            return redacted;
        }

        foreach (var name in factory.ConfigSchema.SecretFieldNames)
        {
            if (config.ContainsKey(name))
            {
                config[name] = "***";
            }
        }

        return config;
    }

    /// <summary>Placement-rule tag syntax (contracts.md): 1-32 characters, <c>[a-z0-9][a-z0-9._-]*</c>. Kept
    /// deliberately narrow so a tag is safe to write unquoted in the rules YAML and in a CLI argument.</summary>
    private static bool IsValidTag(string tag)
    {
        if (tag.Length is 0 or > 32 || !(char.IsAsciiLetterLower(tag[0]) || char.IsAsciiDigit(tag[0])))
        {
            return false;
        }

        for (var i = 1; i < tag.Length; i++)
        {
            var c = tag[i];
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c is not ('.' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Reads a JSON integer field regardless of whether the node is JsonElement-backed (config
    /// parsed off the wire) or CLR-value-backed (config built in-process, e.g. by tests) — <c>JsonValue</c>
    /// only round-trips <c>TryGetValue&lt;T&gt;</c> for the exact CLR type it was constructed with unless it
    /// is JsonElement-backed.</summary>
    private static bool TryReadInteger(JsonObject config, string name, out long value)
    {
        value = 0;
        if (!config.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue(out long asLong))
        {
            value = asLong;
            return true;
        }

        if (jsonValue.TryGetValue(out int asInt))
        {
            value = asInt;
            return true;
        }

        if (jsonValue.TryGetValue(out double asDouble))
        {
            value = (long)asDouble;
            return true;
        }

        return false;
    }

    private JsonObject EncryptConfig(JsonObject source, ConfigSchema schema)
    {
        var clone = JsonNode.Parse(source.ToJsonString()) as JsonObject ?? [];
        foreach (var name in schema.SecretFieldNames)
        {
            if (clone.TryGetPropertyValue(name, out var node) && node is JsonValue value && value.TryGetValue<string>(out var plaintext))
            {
                clone[name] = protector.Protect(plaintext);
            }
        }

        return clone;
    }
}

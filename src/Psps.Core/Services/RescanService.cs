using System.Text.Json;
using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Reconciling one partition's provider tree with the index (FS §4.4, §11, DS §8.8): the walk that
/// makes "the files are on the providers, as themselves" (ADR-0009) worth something — an index that is lost,
/// restored from an older snapshot, or simply behind can be caught up from the objects alone.
///
/// <para><b>It never deletes anything.</b> Not a provider object, not an index row. FS §7's closed list of
/// code paths allowed to delete a provider object does not include this one, and the only provider WRITES it
/// makes are the ones FS §4.4 asks for: an import conflict MOVES the found object into a trash slot and
/// writes the slot's sidecar beside it. Stale upload temporaries are counted and handed to the
/// <c>upload-cleanup</c> job, which owns that delete.</para>
///
/// <para><b>One object at a time.</b> Each path is reconciled in its own short transaction, so a path that
/// cannot be reconciled — a name no virtual path can hold, a trash slot whose sidecar is gone, a provider
/// that refuses one read — is logged, counted as <c>skipped</c>, and the walk carries on. A rescan is the
/// tool an operator reaches for when things are already wrong; abandoning it at the first damaged path would
/// be exactly the wrong reflex.</para>
///
/// <para><b>Phases.</b> (1) walk the provider tree and stamp every blob the walk MEETS with
/// <c>last_verified_at = startedAt</c>; (2) whatever is left unstamped on this partition did not turn up, so
/// it becomes <c>missing</c> in one narrow UPDATE (<see cref="IBlobRepository.MarkUnseenMissingAsync"/>);
/// (3) <c>used_bytes</c> is recomputed from the blobs themselves, because a cached counter is precisely the
/// sort of thing a lost index gets wrong.</para></summary>
public sealed class RescanService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IUploadRepository uploads,
    IAdapterRegistry adapters,
    NamespaceService ns,
    JobService jobs,
    IUnitOfWork uow,
    IPspsSettings settings,
    IClock clock,
    ILogger<RescanService> log)
{
    /// <summary>How many objects the walk gets through between checkpoints. Big enough that a large
    /// partition is not one row write per file, small enough that a crash costs seconds of re-walking.</summary>
    private const int CheckpointEvery = 500;

    private const int ReadBufferSize = 256 * 1024;

    /// <summary>What an imported file's content type is. A provider listing does not carry one, and guessing
    /// from the extension would invent a fact about somebody's file.</summary>
    private const string DefaultContentType = "application/octet-stream";

    /// <summary>Walks <paramref name="p"/>'s partition and reconciles every object with the index, then
    /// flags what the walk never met and recomputes the partition's <c>used_bytes</c>. The report is
    /// published as the job's result and returned.</summary>
    public async Task<RescanReport> RunAsync(JobContext ctx, RescanParams p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(p);

        var partition = await partitions.GetByIdAsync(p.PartitionId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{p.PartitionId}' does not exist.");

        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        // The counts restart with the walk (the checkpoint's are a diagnostic), but the INSTANT does not:
        // phase 2 asks "what did this rescan not see", and that question belongs to the rescan.
        var startedAt = ctx.Checkpoint<RescanCheckpoint>()?.StartedAt ?? clock.UtcNow;

        // Read once, before the walk: per object it would be a query per temporary, and a session that
        // starts mid-rescan protects a temporary this walk had already judged either way.
        var claimed = (await uploads.ListByPartitionAsync(partition.Id, ct).ConfigureAwait(false))
            .Select(upload => upload.TempPath)
            .ToHashSet(StringComparer.Ordinal);

        var walk = new Walk(partition, adapter, startedAt, startedAt - settings.Upload.SessionTtl, claimed);
        var report = await WalkAsync(ctx, walk, ct).ConfigureAwait(false);

        // Phase 2: whatever this rescan never stamped is not on the provider any more.
        report = report with { Missing = await blobs.MarkUnseenMissingAsync(partition.Id, startedAt, ct).ConfigureAwait(false) };
        if (p.AdoptMissingAsDeleted && report.Missing > 0)
        {
            await AdoptMissingAsync(partition, startedAt, ct).ConfigureAwait(false);
        }

        // Phase 3: the counter, from the rows rather than from whatever the last writer believed.
        await ReconcileUsedBytesAsync(partition, ct).ConfigureAwait(false);

        if (report.StaleTemporaries > 0)
        {
            await EnqueueCleanupAsync(partition, report.StaleTemporaries, ct).ConfigureAwait(false);
        }

        ctx.SetResult(report);

        log.LogInformation(
            "Rescan of partition {PartitionName} imported {Imported}, matched {Matched}, missing {Missing}, mismatched {Mismatched}, " +
            "conflicts {Conflicts}, trash rebuilt {TrashRebuilt}, stale temporaries {StaleTemporaries}, skipped {Skipped}",
            partition.Name,
            report.Imported,
            report.Matched,
            report.Missing,
            report.Mismatched,
            report.Conflicts,
            report.TrashRebuilt,
            report.StaleTemporaries,
            report.Skipped);

        return report;
    }

    /// <summary>Phase 1: every object under the partition root, in one streaming listing.</summary>
    private async Task<RescanReport> WalkAsync(JobContext ctx, Walk walk, CancellationToken ct)
    {
        var report = RescanReport.Empty;
        var seen = 0L;
        string? lastPath = null;

        await foreach (var info in walk.Adapter.ListAsync(ProviderPath.Root, recursive: true, ct).ConfigureAwait(false))
        {
            // A provider directory is not a node of its own: folder rows come from the paths of the files
            // under them, and an empty one was never recoverable by a rescan (FS §3.2).
            if (info.IsFolder || info.Path.IsRoot)
            {
                continue;
            }

            try
            {
                report = await ReconcileAsync(walk, info, report, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(
                    ex, "Rescan of partition {PartitionName} skipped {ProviderPath}", walk.Partition.Name, info.Path.Value);
                report = report with { Skipped = report.Skipped + 1 };
            }

            seen++;
            lastPath = info.Path.Value;

            // Polled between objects and deliberately BEFORE the checkpoint, so a cancel that landed
            // mid-object stops the walk one object earlier; the checkpoint's own write is narrow (DS §8.9),
            // which is what makes a cancel landing INSIDE that window harmless.
            var cancelled = await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false);

            if (cancelled || seen % CheckpointEvery == 0)
            {
                await ctx.CheckpointAsync(
                    new RescanCheckpoint(walk.StartedAt, lastPath, report),
                    new JobProgress(seen, seen, 0, 0, lastPath),
                    ct).ConfigureAwait(false);

                // One scope for the whole job, so without this the change tracker would grow by a node and a
                // blob per imported file and every later write would scan all of them.
                uow.ResetTracking();
            }

            if (cancelled)
            {
                throw new OperationCanceledException($"rescan cancelled after {seen} object(s)");
            }
        }

        return report;
    }

    /// <summary>One object. The first segment says which world it belongs to (<see cref="SpecialNames"/>);
    /// an upload temporary is matched on its NAME as well, because it is written beside its destination and
    /// can therefore sit at any depth (DS §6.1).</summary>
    private async Task<RescanReport> ReconcileAsync(Walk walk, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        var first = info.Path.Segments[0];

        if (SpecialNames.IsSpecial(first) || info.Path.Name.StartsWith(TempObjectCleanup.NamePrefix, StringComparison.Ordinal))
        {
            if (string.Equals(first, TrashPaths.Prefix, StringComparison.Ordinal))
            {
                return await ReconcileTrashAsync(walk, info, report, ct).ConfigureAwait(false);
            }

            // Our own index snapshots (DS §8.11). Not user content, so not imported and not counted.
            return string.Equals(first, IndexPaths.Prefix, StringComparison.Ordinal)
                ? report
                : CountTemporary(walk, info, report);
        }

        return await ReconcileUserObjectAsync(walk, info, report, ct).ConfigureAwait(false);
    }

    /// <summary>An abandoned upload temporary, by exactly the rule <c>UploadCleanupJob</c> deletes by: older
    /// than <c>upload.sessionTtl</c> and claimed by no <c>uploads</c> row. A provider that reports no mtime
    /// is left alone — "unknown age" is not "old".</summary>
    private static RescanReport CountTemporary(Walk walk, ObjectInfo info, RescanReport report) =>
        info.Modified is { } modified && modified < walk.TemporaryCutoff && !walk.ClaimedTempPaths.Contains(info.Path.Value)
            ? report with { StaleTemporaries = report.StaleTemporaries + 1 }
            : report;

    /// <summary><c>.psps-trash/&lt;nodeId&gt;/&lt;name&gt;</c>: a slot the index still knows is matched like
    /// any other object; one it does not is rebuilt from the sidecar beside it, keeping the slot's own node
    /// id so the location stays valid (FS §7).</summary>
    private async Task<RescanReport> ReconcileTrashAsync(Walk walk, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        var segments = info.Path.Segments;
        if (segments.Length != 3)
        {
            log.LogWarning(
                "Rescan of partition {PartitionName} skipped {ProviderPath}: it is not a trash slot object",
                walk.Partition.Name,
                info.Path.Value);
            return report with { Skipped = report.Skipped + 1 };
        }

        // The sidecar describes the slot rather than being content of its own, so it is never counted.
        if (string.Equals(segments[2], TrashPaths.SidecarName, StringComparison.Ordinal))
        {
            return report;
        }

        var nodeId = segments[1];
        var existing = await nodes.GetByIdAsync(nodeId, ct).ConfigureAwait(false);

        if (existing is not null)
        {
            if (existing.State != NodeState.Trashed)
            {
                log.LogWarning(
                    "Rescan of partition {PartitionName} skipped trash slot {NodeId}: its node is {NodeState}, not trashed",
                    walk.Partition.Name,
                    nodeId,
                    existing.State);
                return report with { Skipped = report.Skipped + 1 };
            }

            return await MatchAsync(walk, existing, info, report, ct).ConfigureAwait(false);
        }

        var sidecar = await ReadSidecarAsync(walk.Adapter, nodeId, ct).ConfigureAwait(false);
        if (sidecar is null)
        {
            log.LogWarning(
                "Rescan of partition {PartitionName} could not rebuild trash slot {NodeId}: no readable {SidecarName}",
                walk.Partition.Name,
                nodeId,
                TrashPaths.SidecarName);
            return report with { Skipped = report.Skipped + 1 };
        }

        var md5 = await Md5Async(walk.Adapter, info, ct).ConfigureAwait(false);

        var node = new Node
        {
            // The slot's own id, so the location the object already occupies stays the node's location.
            Id = nodeId,

            // A trashed node has no parent: the folder rows above it are deleted the moment the folder is
            // (FS §7), which is why the sidecar carries the path instead.
            ParentId = null,
            Name = segments[2],
            Kind = NodeKind.File,
            Path = sidecar.OriginalPath,
            State = NodeState.Trashed,
            Size = sidecar.Size,
            ContentType = DefaultContentType,
            Mtime = info.Modified ?? sidecar.TrashedAt,
            CreatedAt = sidecar.TrashedAt,
            UpdatedAt = walk.StartedAt,
            IsCanonical = true,
            TrashedAt = sidecar.TrashedAt,
            TrashOriginalPath = sidecar.OriginalPath,
            TrashReason = sidecar.Reason,
            TrashProviderRef = info.Ref.Json,
        };

        var blob = NewBlob(walk, nodeId, sidecar.Sha256, md5, sidecar.Size, info);
        await AddFileAsync(node, blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Rescan of partition {PartitionName} rebuilt trash slot {NodeId} from its sidecar",
            walk.Partition.Name,
            nodeId);

        return report with { TrashRebuilt = report.TrashRebuilt + 1 };
    }

    /// <summary>An object at a user-visible location: imported when nothing lives at its virtual path,
    /// matched when the index says this very object belongs there, and otherwise a conflict (FS §4.4).</summary>
    private async Task<RescanReport> ReconcileUserObjectAsync(Walk walk, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        // TryParse also NFC-normalises (ADR-0015), so a provider holding a decomposed name is imported under
        // the composed one — the only spelling the index, and therefore every client, can address.
        if (!VirtualPath.TryParse("/" + info.Path.Value, out var path, out var reason))
        {
            log.LogWarning(
                "Rescan of partition {PartitionName} skipped {ProviderPath}: {Reason}",
                walk.Partition.Name,
                info.Path.Value,
                reason);
            return report with { Skipped = report.Skipped + 1 };
        }

        var live = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false);
        if (live is null)
        {
            return await ImportAsync(walk, path, info, report, ct).ConfigureAwait(false);
        }

        // "The index already says this object is here" means all of it: a file, on this partition, whose
        // blob's object physically lives at this node. A dedup REFERENCE has no object of its own, so an
        // object at its path is something else that arrived there.
        if (live.Kind == NodeKind.File
            && live.BlobId is { } blobId
            && await blobs.GetByIdAsync(blobId, ct).ConfigureAwait(false) is { } blob
            && string.Equals(blob.PartitionId, walk.Partition.Id, StringComparison.Ordinal)
            && string.Equals(blob.HolderNodeId, live.Id, StringComparison.Ordinal))
        {
            return await CompareAsync(walk, blob, info, report, ct).ConfigureAwait(false);
        }

        return await ImportConflictAsync(walk, path, info, report, ct).ConfigureAwait(false);
    }

    /// <summary>FS §4.4 import: a node at the mirrored virtual path, a blob for the object as it stands, and
    /// the folder rows above it. <c>used_bytes</c> is not adjusted here — phase 3 recomputes it from the
    /// blobs, which is the only figure a rescan should trust.</summary>
    private async Task<RescanReport> ImportAsync(Walk walk, VirtualPath path, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        if (path.IsVolume)
        {
            // A file needs a parent folder (FS §3.1): an object sitting directly in the partition root has
            // no virtual path that a client could ever address.
            log.LogWarning(
                "Rescan of partition {PartitionName} skipped {ProviderPath}: a file must live inside a top-level folder",
                walk.Partition.Name,
                info.Path.Value);
            return report with { Skipped = report.Skipped + 1 };
        }

        var (sha256, md5) = await HashesAsync(walk.Adapter, info, ct).ConfigureAwait(false);
        var parent = await ns.EnsureFolderAsync(path.Parent, ct).ConfigureAwait(false);

        var nodeId = Id.New(Id.Node);
        var node = new Node
        {
            Id = nodeId,
            ParentId = parent.Id,
            Name = path.Name,
            Kind = NodeKind.File,
            Path = path.Value,
            State = NodeState.Live,
            Size = info.Size,
            ContentType = DefaultContentType,
            Mtime = info.Modified ?? walk.StartedAt,
            CreatedAt = walk.StartedAt,
            UpdatedAt = walk.StartedAt,
            IsCanonical = true,
        };

        await AddFileAsync(node, NewBlob(walk, nodeId, sha256, md5, info.Size, info), ct).ConfigureAwait(false);
        return report with { Imported = report.Imported + 1 };
    }

    /// <summary>FS §4.4 conflict: the virtual path is already taken by a live node, so the object found here
    /// is MOVED into a trash slot of its own with <c>reason: import-conflict</c> and the path it wanted
    /// recorded as its <c>originalPath</c>. Nothing is deleted and the live node is not touched; the user
    /// restores the loser somewhere else with <c>--to</c> if they want it.</summary>
    private async Task<RescanReport> ImportConflictAsync(Walk walk, VirtualPath path, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        var (sha256, md5) = await HashesAsync(walk.Adapter, info, ct).ConfigureAwait(false);

        var nodeId = Id.New(Id.Node);
        var sidecar = new TrashSidecar(path.Value, TrashReasons.ImportConflict, walk.StartedAt, sha256, info.Size);

        // Provider first, index second — DS §8.3's order everywhere a blob's object moves: a failure after
        // this point leaves a self-describing slot the next rescan rebuilds from its sidecar.
        var moved = await walk.Adapter.MoveAsync(info.Ref, TrashPaths.Object(nodeId, path.Name), ct).ConfigureAwait(false);
        await BlobService.WriteSidecarAsync(walk.Adapter, nodeId, sidecar, ct).ConfigureAwait(false);

        var node = new Node
        {
            Id = nodeId,
            ParentId = null,
            Name = path.Name,
            Kind = NodeKind.File,
            Path = path.Value,
            State = NodeState.Trashed,
            Size = info.Size,
            ContentType = DefaultContentType,
            Mtime = info.Modified ?? walk.StartedAt,
            CreatedAt = walk.StartedAt,
            UpdatedAt = walk.StartedAt,
            IsCanonical = true,
            TrashedAt = walk.StartedAt,
            TrashOriginalPath = path.Value,
            TrashReason = TrashReasons.ImportConflict,
            TrashProviderRef = moved.Ref.Json,
        };

        var blob = NewBlob(walk, nodeId, sha256, md5, info.Size, info);
        blob.ProviderRef = moved.Ref.Json;

        // A move can rewrite the object's provider hash (S3's CopyObject collapses a multipart object into a
        // single part), and only the transfer's own response knows (ADR-0016).
        moved.ApplyTo(blob);
        await AddFileAsync(node, blob, ct).ConfigureAwait(false);

        log.LogInformation(
            "Rescan of partition {PartitionName} found an object at an occupied path and trashed it as {NodeId} (import-conflict)",
            walk.Partition.Name,
            nodeId);

        return report with { Conflicts = report.Conflicts + 1 };
    }

    /// <summary>The node is the index's answer for this object: compare and stamp. Reached from both the
    /// live tree and a known trash slot.</summary>
    private async Task<RescanReport> MatchAsync(Walk walk, Node node, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
        if (blob is null || !string.Equals(blob.PartitionId, walk.Partition.Id, StringComparison.Ordinal))
        {
            log.LogWarning(
                "Rescan of partition {PartitionName} skipped node {NodeId}: it has no blob on this partition",
                walk.Partition.Name,
                node.Id);
            return report with { Skipped = report.Skipped + 1 };
        }

        return await CompareAsync(walk, blob, info, report, ct).ConfigureAwait(false);
    }

    /// <summary>Existence is already proven — the object is in the listing — so what is left is length and,
    /// when both sides name the SAME algorithm, the provider's own hash. Two hashes of different kinds are
    /// never compared: an md5 and a quickxor over the same bytes are different strings.</summary>
    private async Task<RescanReport> CompareAsync(Walk walk, Blob blob, ObjectInfo info, RescanReport report, CancellationToken ct)
    {
        var (status, detail) = Verdict(blob, info);

        // The verdict is written by compare-and-update on the identity it was decided from. A rescan holds no
        // path locks (DS §8.8), so an overwrite or a migration commits while it walks, and writing the whole
        // row back would stamp this walk's partition, holder and ref over the writer that moved the blob —
        // re-pointing a live blob at the object that writer left behind, which a later purge would then
        // delete. `last_verified_at` is stamped for every verdict, not just the good one: the object IS
        // there, so phase 2 must not go on to call it missing as well. `provider_ref` travels with it because
        // the rescan is the authority on WHERE the object is — an index restored from an older snapshot may
        // hold a ref from before a move.
        var wrote = await uow.RunInTransactionAsync(
            innerCt => blobs.TryStampVerdictAsync(
                new BlobVerdict(
                    blob.Id,
                    blob.PartitionId,
                    blob.HolderNodeId,
                    blob.ProviderRef,
                    status,
                    detail,
                    walk.StartedAt,
                    NewProviderRef: info.Ref.Json),
                innerCt),
            ct).ConfigureAwait(false);

        if (!wrote)
        {
            // Ids only: the blob's paths are user data (DS §9).
            log.LogInformation(
                "Rescan of partition {PartitionName} skipped blob {BlobId}: its row moved while the walk was reading it",
                walk.Partition.Name,
                blob.Id);
            return report with { Skipped = report.Skipped + 1 };
        }

        return status == VerifyStatus.Ok
            ? report with { Matched = report.Matched + 1 }
            : report with { Mismatched = report.Mismatched + 1 };
    }

    private static (VerifyStatus Status, string? Detail) Verdict(Blob blob, ObjectInfo info)
    {
        if (blob.Size != info.Size)
        {
            return (VerifyStatus.SizeMismatch, $"expected {blob.Size}, provider reports {info.Size}");
        }

        if (blob.ProviderHashKind is { } kind
            && blob.ProviderHash is { } expected
            && string.Equals(kind, info.ProviderHashKind, StringComparison.Ordinal)
            && info.ProviderHash is { } actual
            && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            return (VerifyStatus.HashMismatch, $"{kind} expected {expected} got {actual}");
        }

        return (VerifyStatus.Ok, null);
    }

    /// <summary>FS §11 <c>adoptMissingAsDeleted</c>: the live files behind the blobs this rescan never met
    /// stop being listed. The blob rows keep <c>missing</c> — the damage is still the thing to look at in
    /// <c>psps integrity list</c> — and nothing on any provider is touched.</summary>
    private async Task AdoptMissingAsync(Partition partition, DateTimeOffset startedAt, CancellationToken ct)
    {
        // Collected before anything is written: the walk of a partition's blobs and the updates to their
        // nodes share one connection, and a write inside an open stream is not worth the risk.
        //
        // The set has to be EXACTLY the one MarkUnseenMissingAsync flagged, `created_at` clause included: a
        // blob committed by an upload that ran alongside this rescan was never in the walk's reach, and
        // hiding a file somebody uploaded a second ago is the worst thing this option could do.
        var unseen = new List<string>();
        await foreach (var blob in blobs.StreamByPartitionAsync(partition.Id, ct).ConfigureAwait(false))
        {
            if (blob.CreatedAt < startedAt && (blob.LastVerifiedAt is not { } verified || verified < startedAt))
            {
                unseen.Add(blob.Id);
            }
        }

        var hidden = 0;
        foreach (var blobId in unseen)
        {
            foreach (var node in await nodes.ListByBlobAsync(blobId, ct).ConfigureAwait(false))
            {
                if (node.State != NodeState.Live)
                {
                    continue;
                }

                node.State = NodeState.Missing;
                node.UpdatedAt = startedAt;
                await uow.RunInTransactionAsync(innerCt => nodes.UpdateAsync(node, innerCt), ct).ConfigureAwait(false);
                hidden++;
            }
        }

        if (hidden > 0)
        {
            log.LogWarning(
                "Rescan of partition {PartitionName} hid {HiddenCount} file(s) whose objects are gone (adoptMissingAsDeleted)",
                partition.Name,
                hidden);
        }
    }

    /// <summary>Phase 3: <c>used_bytes</c> from the blob rows. Any correction is a WARNING with both
    /// figures — the counter having drifted is a bug somewhere, and a silent fix hides it.</summary>
    private async Task ReconcileUsedBytesAsync(Partition partition, CancellationToken ct)
    {
        var actual = await blobs.SumSizeByPartitionAsync(partition.Id, ct).ConfigureAwait(false);
        var current = (await partitions.GetByIdAsync(partition.Id, ct).ConfigureAwait(false))?.UsedBytes ?? partition.UsedBytes;
        if (actual == current)
        {
            return;
        }

        log.LogWarning(
            "Rescan corrected used_bytes on partition {PartitionName} from {OldUsedBytes} to {NewUsedBytes}",
            partition.Name,
            current,
            actual);

        // One narrow UPDATE (IPartitionRepository never writes the counters through the whole row), so a
        // concurrent upload's accounting is not rolled back by this.
        await partitions.AdjustUsedBytesAsync(partition.Id, actual - current, ct).ConfigureAwait(false);
    }

    /// <summary>The stale temporaries are REPORTED here and DELETED by <c>upload-cleanup</c>, which is the
    /// one code path FS §7 lets discard an upload temporary. One job per rescan; a cleanup already queued or
    /// running is doing exactly this work already.</summary>
    private async Task EnqueueCleanupAsync(Partition partition, long stale, CancellationToken ct)
    {
        try
        {
            var job = await jobs.EnqueueAsync(new EnqueueJob(JobKinds.UploadCleanup, new object(), [], []), ct).ConfigureAwait(false);
            log.LogInformation(
                "Rescan of partition {PartitionName} found {StaleCount} stale upload temporaries; enqueued upload-cleanup job {JobId}",
                partition.Name,
                stale,
                job.Id);
        }
        catch (JobConflictException)
        {
            log.LogInformation(
                "Rescan of partition {PartitionName} found {StaleCount} stale upload temporaries; an upload-cleanup job is already active",
                partition.Name,
                stale);
        }
    }

    /// <summary>The FK-safe write order for a new file (<c>nodes.blob_id</c> and <c>blobs.holder_node_id</c>
    /// are both non-deferrable RESTRICT foreign keys): the node first with no blob, then the blob naming it
    /// as holder, then the node pointed at the blob.</summary>
    private Task AddFileAsync(Node node, Blob blob, CancellationToken ct) =>
        uow.RunInTransactionAsync(
            async innerCt =>
            {
                await nodes.AddAsync(node, innerCt).ConfigureAwait(false);
                await blobs.AddAsync(blob, innerCt).ConfigureAwait(false);
                node.BlobId = blob.Id;
                await nodes.UpdateAsync(node, innerCt).ConfigureAwait(false);
            },
            ct);

    private static Blob NewBlob(Walk walk, string holderNodeId, string sha256, string md5, long size, ObjectInfo info) => new()
    {
        Id = Id.New(Id.Blob),
        Sha256 = sha256,
        Md5 = md5,
        Size = size,

        // The ETag a client sees for a file uploaded in one request is its quoted MD5 (FS §6.1), and an
        // imported object has no upload to have produced anything else.
        ETag = $"\"{md5}\"",

        // Verbatim from the listing (ADR-0016) — never inferred from which hash fields happen to be set.
        ProviderHashKind = info.ProviderHashKind,
        ProviderHash = info.ProviderHash,
        PartitionId = walk.Partition.Id,
        ProviderRef = info.Ref.Json,
        HolderNodeId = holderNodeId,
        RefCount = 1,
        CreatedAt = walk.StartedAt,

        // Met by this rescan, so phase 2 must leave it alone.
        LastVerifiedAt = walk.StartedAt,
        VerifyStatus = VerifyStatus.Ok,
    };

    /// <summary>Both content hashes. A provider that reports BOTH (Drive) costs nothing; anything less is
    /// exactly one read of the object, because the MD5 is needed for the ETag whatever the SHA-256
    /// situation. Nothing is buffered: the bytes stream past a fixed buffer.</summary>
    private static async Task<(string Sha256, string Md5)> HashesAsync(IStorageAdapter adapter, ObjectInfo info, CancellationToken ct)
    {
        if (info.Sha256 is { Length: > 0 } reportedSha && info.Md5 is { Length: > 0 } reportedMd5)
        {
            return (reportedSha.ToLowerInvariant(), reportedMd5.ToLowerInvariant());
        }

        var sha256 = new IncrementalSha256();
        var md5 = new IncrementalMd5();

        await using var stream = await adapter.OpenReadAsync(info.Ref, null, ct).ConfigureAwait(false);
        var buffer = new byte[ReadBufferSize];
        int taken;
        while ((taken = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            sha256.Append(buffer.AsSpan(0, taken));
            md5.Append(buffer.AsSpan(0, taken));
        }

        return (Convert.ToHexStringLower(sha256.Finish()), Convert.ToHexStringLower(md5.Finish()));
    }

    /// <summary>The MD5 alone — what a trash rebuild needs, since the sidecar already carries the SHA-256.</summary>
    private static async Task<string> Md5Async(IStorageAdapter adapter, ObjectInfo info, CancellationToken ct) =>
        info.Md5 is { Length: > 0 } reported
            ? reported.ToLowerInvariant()
            : (await HashesAsync(adapter, info, ct).ConfigureAwait(false)).Md5;

    /// <summary>The slot's <c>.psps-meta.json</c>, or null when there is none or it cannot be read as one. A
    /// sidecar is a few hundred bytes of our own JSON, not a user file, so reading it whole breaks no
    /// rule.</summary>
    private static async Task<TrashSidecar?> ReadSidecarAsync(IStorageAdapter adapter, string nodeId, CancellationToken ct)
    {
        var info = await adapter.StatAsync(TrashPaths.Sidecar(nodeId), ct).ConfigureAwait(false);
        if (info is null)
        {
            return null;
        }

        string json;
        await using (var stream = await adapter.OpenReadAsync(info.Ref, null, ct).ConfigureAwait(false))
        {
            using var reader = new StreamReader(stream);
            json = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
        }

        try
        {
            return TrashSidecar.FromJson(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Everything one walk needs that does not change between objects.</summary>
    private sealed record Walk(
        Partition Partition,
        IStorageAdapter Adapter,
        DateTimeOffset StartedAt,
        DateTimeOffset TemporaryCutoff,
        HashSet<string> ClaimedTempPaths);
}

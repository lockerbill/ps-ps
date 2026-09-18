using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Services;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>scrub</c> job (FS §8.2, DS §8.7): walk blobs in id order and hand each one to
/// <see cref="IntegrityService"/>, which decides the verdict. This owns the walk — the cursor, the sample,
/// which partitions are worth asking, and the counting.
///
/// <para><b>It never writes to a provider.</b> Every provider call it makes is a <c>StatAsync</c> or an
/// <c>OpenReadAsync</c> inside the verify. A missing object is reported, never tidied up; FS §7's list of
/// code paths allowed to delete a provider object does not include this one, and remediation is the
/// operator's.</para>
///
/// <para><b>Partitions it cannot ask are skipped, not condemned.</b> A partition that is
/// <c>disabled</c>, <c>unreachable</c> or already <c>drained</c> is not evidence about its blobs, so its rows
/// are left exactly as they were and counted as skipped. The same goes for a blob whose index row is too
/// damaged to locate: one broken row must not fail a sweep over a million good ones.</para>
///
/// <para><b>The sample is stable.</b> A sampled full scrub draws per blob from a seed built out of the JOB id
/// and the BLOB id, not from a running <c>Random</c>: a job re-queued after a crash resumes mid-walk, and a
/// running sequence would then draw a different set from the one the first half was chosen from. The seed is
/// an FNV-1a over the two ids rather than <c>string.GetHashCode</c>, which is randomised per process and
/// would give a resumed job a different answer for the very same blob.</para></summary>
public sealed class ScrubJob(
    IBlobRepository blobs,
    INodeRepository nodes,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IntegrityService integrity,
    IUnitOfWork uow,
    ILogger<ScrubJob> log) : IJobHandler
{
    public string Kind => JobKinds.Scrub;

    public async Task RunAsync(JobContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var parameters = ctx.Params<ScrubParams>()
            ?? throw new InvalidOperationException("scrub has no parameters");

        if (!ScrubLevels.IsValid(parameters.Level))
        {
            throw new ValidationException(
                $"Unknown scrub level '{parameters.Level}' (expected '{ScrubLevels.Metadata}' or '{ScrubLevels.Full}').");
        }

        var full = string.Equals(parameters.Level, ScrubLevels.Full, StringComparison.Ordinal);
        var counts = ctx.Checkpoint<ScrubCheckpoint>() ?? new ScrubCheckpoint(null, 0, 0, 0, 0, 0, 0, 0);
        var cursor = counts.LastBlobId;
        var total = counts.Checked + counts.Skipped + await RemainingAsync(parameters.PartitionId, ct).ConfigureAwait(false);

        // One lookup per partition rather than one per blob: a sweep of a million blobs over four partitions
        // is four adapter builds.
        var targets = new Dictionary<string, PartitionTarget>(StringComparer.Ordinal);

        var stream = parameters.PartitionId is null
            ? blobs.StreamAllAsync(cursor, ct)
            : blobs.StreamByPartitionAsync(parameters.PartitionId, cursor, ct);

        await foreach (var blob in stream.ConfigureAwait(false))
        {
            var target = await ResolveAsync(targets, blob.PartitionId, ct).ConfigureAwait(false);

            if (target.Adapter is null)
            {
                counts = counts with { Skipped = counts.Skipped + 1 };
            }
            else if (full && !InSample(ctx.Job.Id, blob.Id, parameters.SamplePercent))
            {
                counts = counts with { Skipped = counts.Skipped + 1 };
            }
            else
            {
                counts = await VerifyAsync(ctx, blob, target, full, counts, ct).ConfigureAwait(false);
            }

            cursor = blob.Id;

            // Polled between blobs and deliberately BEFORE the checkpoint, for the reason DrainJob spells
            // out: the poll stops the sweep one blob earlier, and the checkpoint's own write is narrow
            // (DS §8.9), which is what makes a cancel landing inside that window harmless.
            var cancelled = await ctx.IsCancelRequestedAsync(ct).ConfigureAwait(false);

            counts = counts with { LastBlobId = cursor };
            await ctx.CheckpointAsync(
                counts,
                new JobProgress(counts.Checked + counts.Skipped, total, 0, 0, blob.Id),
                ct).ConfigureAwait(false);

            // One scope for the whole job, so the change tracker would otherwise grow by a blob and a node
            // per item and every later write would scan all of them.
            uow.ResetTracking();

            if (cancelled)
            {
                throw new OperationCanceledException($"scrub cancelled after {counts.Checked} blob(s)");
            }
        }

        ctx.SetResult(new ScrubResult(
            counts.Checked, counts.Ok, counts.Missing, counts.SizeMismatch, counts.HashMismatch, counts.Unverifiable, counts.Skipped));

        log.LogInformation(
            "Job {JobId} scrubbed {Checked} blob(s) at level {Level}: {Ok} ok, {Missing} missing, {SizeMismatch} size-mismatch, " +
            "{HashMismatch} hash-mismatch, {Unverifiable} unverifiable, {Skipped} skipped",
            ctx.Job.Id,
            counts.Checked,
            parameters.Level,
            counts.Ok,
            counts.Missing,
            counts.SizeMismatch,
            counts.HashMismatch,
            counts.Unverifiable,
            counts.Skipped);
    }

    /// <summary>Verifies one blob and folds the verdict into the running counts. A damaged index row — no
    /// holder node — is counted as skipped and logged: it is a bug to fix, not a reason to abandon the
    /// sweep.</summary>
    private async Task<ScrubCheckpoint> VerifyAsync(
        JobContext ctx,
        Blob blob,
        PartitionTarget target,
        bool full,
        ScrubCheckpoint counts,
        CancellationToken ct)
    {
        var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false);
        if (holder is null)
        {
            log.LogWarning(
                "Job {JobId} skipped blob {BlobId}: its holder node {NodeId} no longer exists",
                ctx.Job.Id,
                blob.Id,
                blob.HolderNodeId);
            return counts with { Skipped = counts.Skipped + 1 };
        }

        var status = full
            ? await integrity.VerifyFullAsync(blob, holder, target.Partition!, target.Adapter!, ct).ConfigureAwait(false)
            : await integrity.VerifyMetadataAsync(blob, holder, target.Partition!, target.Adapter!, ct).ConfigureAwait(false);

        if (status is null)
        {
            // The blob moved while it was being verified (an overwrite, a migration, a drain), so this pass
            // has nothing true to say about it and nothing was written. Counted as skipped, not checked.
            return counts with { Skipped = counts.Skipped + 1 };
        }

        counts = counts with { Checked = counts.Checked + 1 };
        return status switch
        {
            VerifyStatus.Ok => counts with { Ok = counts.Ok + 1 },
            VerifyStatus.Missing => counts with { Missing = counts.Missing + 1 },
            VerifyStatus.SizeMismatch => counts with { SizeMismatch = counts.SizeMismatch + 1 },
            VerifyStatus.HashMismatch => counts with { HashMismatch = counts.HashMismatch + 1 },
            _ => counts with { Unverifiable = counts.Unverifiable + 1 },
        };
    }

    /// <summary>The partition and adapter for a blob, built once per partition. A partition that is not
    /// <c>active</c>, <c>readonly</c> or <c>draining</c> — or whose adapter will not build at all — yields a
    /// null adapter, which the caller counts as a skip.</summary>
    private async Task<PartitionTarget> ResolveAsync(
        Dictionary<string, PartitionTarget> cache,
        string partitionId,
        CancellationToken ct)
    {
        if (cache.TryGetValue(partitionId, out var cached))
        {
            return cached;
        }

        var partition = await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false);
        PartitionTarget target;

        if (partition is null)
        {
            log.LogWarning("Scrub skipped partition {PartitionId}: its row no longer exists", partitionId);
            target = new PartitionTarget(null, null);
        }
        else if (partition.State is not (PartitionState.Active or PartitionState.ReadOnly or PartitionState.Draining))
        {
            log.LogInformation(
                "Scrub skipped partition {PartitionName}: it is {PartitionState}", partition.Name, partition.State);
            target = new PartitionTarget(partition, null);
        }
        else
        {
            try
            {
                target = new PartitionTarget(partition, await adapters.GetAsync(partition, ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is StorageException or PspsException)
            {
                // A provider we cannot even open is not evidence about its blobs.
                log.LogWarning(ex, "Scrub skipped partition {PartitionName}: its adapter could not be built", partition.Name);
                target = new PartitionTarget(partition, null);
            }
        }

        cache[partitionId] = target;
        return target;
    }

    private Task<int> RemainingAsync(string? partitionId, CancellationToken ct) =>
        partitionId is null ? CountEverythingAsync(ct) : partitions.CountBlobsAsync(partitionId, ct);

    private async Task<int> CountEverythingAsync(CancellationToken ct)
    {
        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        var total = 0;
        foreach (var partition in all)
        {
            total += await partitions.CountBlobsAsync(partition.Id, ct).ConfigureAwait(false);
        }

        return total;
    }

    /// <summary>Whether this blob is in this job's sample. Null (or 100) is everything; the draw is a
    /// function of the job id and the blob id alone, so it is the same answer before and after a restart.</summary>
    private static bool InSample(string jobId, string blobId, double? samplePercent)
    {
        if (samplePercent is not { } percent || percent >= 100)
        {
            return true;
        }

        if (percent <= 0)
        {
            return false;
        }

        return new Random(unchecked((int)Fnv1a(jobId, blobId))).NextDouble() * 100 < percent;
    }

    /// <summary>FNV-1a over the two ids. <see cref="string.GetHashCode()"/> is randomised per process, so a
    /// job that resumed in a new process would draw a different sample for the very same blob.</summary>
    private static uint Fnv1a(string first, string second)
    {
        const uint Offset = 2166136261;
        const uint Prime = 16777619;

        var hash = Offset;
        foreach (var c in first)
        {
            hash = (hash ^ c) * Prime;
        }

        hash = (hash ^ '|') * Prime;

        foreach (var c in second)
        {
            hash = (hash ^ c) * Prime;
        }

        return hash;
    }

    /// <summary>A partition and the adapter to reach it with. A null <see cref="Adapter"/> means "do not ask
    /// this provider anything", whether because the row is gone, the partition is switched off, or the
    /// adapter would not build.</summary>
    private sealed record PartitionTarget(Partition? Partition, IStorageAdapter? Adapter);
}

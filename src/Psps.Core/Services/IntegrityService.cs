using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>What verifying ONE blob decides, and how the damage is read back (FS §8.2, DS §8.7). The
/// <c>scrub</c> job owns the walk; this owns the judgement.
///
/// <para><b>It never repairs.</b> Neither level writes, moves or deletes anything at a provider — a scrub
/// reports what it found and an operator decides. That is why <c>scrub</c> is absent from the FS §7 list of
/// code paths allowed to delete a provider object, and why the only provider calls below are
/// <c>StatAsync</c> and <c>OpenReadAsync</c>.</para>
///
/// <para><b>It is honest about what it checked.</b> A provider with no checksum of its own (LocalFs) can
/// only be asked whether the object is there and how long it is, so <c>metadata</c> records <c>ok</c> with
/// the detail <c>size only</c> rather than a bare <c>ok</c> that would read as "the bytes are right". Two
/// hashes of DIFFERENT kinds are never compared for the same reason: an md5 and a quickxor over the same
/// bytes are different strings, so comparing them would flag every blob on the partition.</para>
///
/// <para><b>A weaker check never overrules a stronger finding.</b> That same <c>size only</c> pass leaves a
/// blob already recorded as <c>hash-mismatch</c> exactly as it is (its <c>lastVerifiedAt</c> moves, its detail
/// gains "(size only re-check)"). Remediation is manual (FS §8.2), so the finding has to survive until
/// somebody acts on it; a weekly size-only sweep that reset it would erase the one thing worth seeing in
/// <c>psps integrity list</c>. <c>missing</c> and <c>size-mismatch</c> ARE cleared, because existence and
/// length are precisely what the pass verified.</para>
///
/// <para><b>A provider that cannot answer is not a verdict.</b> A stat or a read that fails for any reason
/// other than "not found" leaves the blob <c>unverifiable</c> with the provider's own message, and the sweep
/// moves on: an expired token or a five-minute outage must not be recorded as data loss.</para></summary>
public sealed class IntegrityService(
    IBlobRepository blobs,
    INodeRepository nodes,
    IPartitionRepository partitions,
    JobService jobs,
    IUnitOfWork uow,
    IClock clock,
    ILogger<IntegrityService> log)
{
    /// <summary>The statuses <c>GET /v1/integrity/issues</c> is about: everything that is not
    /// <see cref="VerifyStatus.Ok"/>.</summary>
    private static readonly VerifyStatus[] NotOk =
        [VerifyStatus.Missing, VerifyStatus.SizeMismatch, VerifyStatus.HashMismatch, VerifyStatus.Unverifiable];

    /// <summary>Big enough that a scrub of a large file is a handful of reads, small enough that a hundred
    /// blobs in flight is not a hundred megabytes.</summary>
    private const int ReadBufferSize = 256 * 1024;

    /// <summary>FS §8.2: what a pass that could confirm existence and length, and nothing about the content,
    /// records instead of a bare <c>ok</c>.</summary>
    private const string SizeOnly = "size only";

    private const string SizeOnlyNote = "(size only re-check)";

    /// <summary>FS §8.2 <c>metadata</c>: ask the provider what it holds at the holder's location and compare
    /// existence, size, and the provider's own hash when both sides name the same algorithm.</summary>
    public async Task<VerifyStatus?> VerifyMetadataAsync(
        Blob blob,
        Node holder,
        Partition partition,
        IStorageAdapter adapter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(adapter);

        var location = BlobService.LocationOf(holder);

        ObjectInfo? info;
        try
        {
            info = await adapter.StatAsync(location, ct).ConfigureAwait(false);
        }
        catch (StorageNotFoundException)
        {
            return await StampAsync(blob, VerifyStatus.Missing, $"object not found at {location}", partition, ct).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            // Adapters scrub credentials out of their messages before they raise (DS §5), so the provider's
            // own words are safe to record and are the only thing that tells an operator WHY.
            return await StampAsync(blob, VerifyStatus.Unverifiable, ex.Message, partition, ct).ConfigureAwait(false);
        }

        if (info is null)
        {
            return await StampAsync(blob, VerifyStatus.Missing, $"object not found at {location}", partition, ct).ConfigureAwait(false);
        }

        if (info.Size != blob.Size)
        {
            return await StampAsync(
                blob, VerifyStatus.SizeMismatch, $"expected {blob.Size}, provider reports {info.Size}", partition, ct).ConfigureAwait(false);
        }

        // Comparable only when both sides have a hash AND agree which algorithm it is (ADR-0016).
        var comparable = blob.ProviderHash is not null
            && blob.ProviderHashKind is not null
            && info.ProviderHash is not null
            && string.Equals(blob.ProviderHashKind, info.ProviderHashKind, StringComparison.Ordinal);

        if (!comparable)
        {
            return await StampSizeOnlyAsync(blob, partition, ct).ConfigureAwait(false);
        }

        return string.Equals(blob.ProviderHash, info.ProviderHash, StringComparison.OrdinalIgnoreCase)
            ? await StampAsync(blob, VerifyStatus.Ok, null, partition, ct).ConfigureAwait(false)
            : await StampAsync(
                blob,
                VerifyStatus.HashMismatch,
                $"{blob.ProviderHashKind} expected {blob.ProviderHash} got {info.ProviderHash}",
                partition,
                ct).ConfigureAwait(false);
    }

    /// <summary>FS §8.2 <c>full</c>: read the object back and recompute SHA-256 — the only level that catches
    /// corruption on a provider with no checksum of its own. The bytes stream past a buffer; nothing is
    /// buffered whole.</summary>
    public async Task<VerifyStatus?> VerifyFullAsync(
        Blob blob,
        Node holder,
        Partition partition,
        IStorageAdapter adapter,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(blob);
        ArgumentNullException.ThrowIfNull(holder);
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(adapter);

        var location = BlobService.LocationOf(holder);

        // The full pass has the bytes in its hands, so it is the one chance to learn the provider hash a blob
        // was never given — one uploaded to a provider that reported none, or migrated from one.
        var providerKind = blob.ProviderHashKind is null ? ProviderHashKinds.ForCapabilities(adapter.Capabilities) : null;
        var providerHasher = NewHasherOrNull(providerKind);

        var sha256 = new IncrementalSha256();
        long read = 0;

        try
        {
            await using var stream = await adapter.OpenReadAsync(new ProviderRef(blob.ProviderRef), null, ct).ConfigureAwait(false);
            var buffer = new byte[ReadBufferSize];
            int taken;
            while ((taken = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                sha256.Append(buffer.AsSpan(0, taken));
                providerHasher?.Append(buffer.AsSpan(0, taken));
                read += taken;
            }
        }
        catch (StorageNotFoundException)
        {
            return await StampAsync(blob, VerifyStatus.Missing, $"object not found at {location}", partition, ct).ConfigureAwait(false);
        }
        catch (StorageException ex)
        {
            return await StampAsync(blob, VerifyStatus.Unverifiable, ex.Message, partition, ct).ConfigureAwait(false);
        }

        if (read != blob.Size)
        {
            return await StampAsync(
                blob, VerifyStatus.SizeMismatch, $"expected {blob.Size}, provider reports {read}", partition, ct).ConfigureAwait(false);
        }

        var actual = Convert.ToHexStringLower(sha256.Finish());
        if (!string.Equals(actual, blob.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return await StampAsync(
                blob, VerifyStatus.HashMismatch, $"sha256 expected {blob.Sha256} got {actual}", partition, ct).ConfigureAwait(false);
        }

        // Recorded only for bytes that verified: storing a hash computed over content already known to be
        // wrong would turn a detected corruption into the new baseline.
        (string Kind, string Hash)? learned = providerHasher is null ? null : (providerHasher.Kind, providerHasher.Finish());
        return await StampAsync(blob, VerifyStatus.Ok, null, partition, ct, learned).ConfigureAwait(false);
    }

    /// <summary><c>GET /v1/integrity/issues</c> (FS §13): the non-<c>ok</c> blobs, newest cursor first, each
    /// with every path that references it — live paths as they are, a trashed reference as the path it used
    /// to have marked <c>(trash)</c>, because that is the name an operator knows it by.</summary>
    public async Task<Page<IntegrityIssue>> ListIssuesAsync(string? partitionId, string? cursor, int limit, CancellationToken ct)
    {
        var page = await blobs.ListByVerifyStatusAsync(NotOk, partitionId, cursor, limit, ct).ConfigureAwait(false);

        var items = new List<IntegrityIssue>(page.Items.Count);
        var partitionCache = new Dictionary<string, Partition?>(StringComparer.Ordinal);

        foreach (var blob in page.Items)
        {
            if (!partitionCache.TryGetValue(blob.PartitionId, out var partition))
            {
                partition = await partitions.GetByIdAsync(blob.PartitionId, ct).ConfigureAwait(false);
                partitionCache[blob.PartitionId] = partition;
            }

            var references = await nodes.ListByBlobAsync(blob.Id, ct).ConfigureAwait(false);
            var paths = references
                .Select(node => node.State == NodeState.Trashed
                    ? $"{node.TrashOriginalPath ?? node.Path} (trash)"
                    : node.Path)
                .ToList();

            items.Add(new IntegrityIssue(blob, partition, paths));
        }

        return new Page<IntegrityIssue>(items, page.NextCursor);
    }

    /// <summary>The <c>integrity</c> block of <c>GET /v1/status</c> (FS §13).</summary>
    public async Task<IntegrityCounts> CountsAsync(CancellationToken ct)
    {
        var counts = await blobs.CountByVerifyStatusAsync(ct).ConfigureAwait(false);

        return new IntegrityCounts(
            counts.GetValueOrDefault(VerifyStatus.Ok),
            counts.GetValueOrDefault(VerifyStatus.Missing),
            counts.GetValueOrDefault(VerifyStatus.SizeMismatch),
            counts.GetValueOrDefault(VerifyStatus.HashMismatch),
            counts.GetValueOrDefault(VerifyStatus.Unverifiable));
    }

    /// <summary><c>POST /v1/integrity/scrub</c> (FS §13, admin): validates what the caller asked for and
    /// enqueues the job that does the walking. A scrub declares no partitions and no locked prefixes — it
    /// only ever reads, so there is nothing for another job to be kept away from, and the singleton rule
    /// (<see cref="JobKinds.Singletons"/>) is what keeps two scrubs from fighting over the same rows.</summary>
    public async Task<Job> EnqueueScrubAsync(string? level, string? partitionIdOrName, double? samplePercent, CancellationToken ct)
    {
        if (!ScrubLevels.IsValid(level))
        {
            throw new ValidationException($"'level' must be '{ScrubLevels.Metadata}' or '{ScrubLevels.Full}'.");
        }

        if (samplePercent is < 0 or > 100)
        {
            throw new ValidationException("'samplePercent' must be between 0 and 100.");
        }

        string? partitionId = null;
        if (!string.IsNullOrEmpty(partitionIdOrName))
        {
            var partition = await partitions.GetByIdOrNameAsync(partitionIdOrName, ct).ConfigureAwait(false)
                ?? throw new NotFoundException($"Partition '{partitionIdOrName}' does not exist.");
            partitionId = partition.Id;
        }

        return await jobs.EnqueueAsync(
            new EnqueueJob(JobKinds.Scrub, new ScrubParams(level!, partitionId, samplePercent), [], []),
            ct).ConfigureAwait(false);
    }

    private static ProviderHasher? NewHasherOrNull(string? kind)
    {
        if (kind is null)
        {
            return null;
        }

        try
        {
            return new ProviderHasher(kind);
        }
        catch (NotSupportedException)
        {
            // A composite ETag needs the upload's part boundaries, so there is nothing to learn here.
            return null;
        }
    }

    /// <summary>Writes the verdict by COMPARE-AND-UPDATE on the identity it was decided from (DS §8.7): the
    /// row is stamped only while its <c>partition_id</c>, <c>holder_node_id</c> and <c>provider_ref</c> are
    /// still the ones this check stat'd or read.
    ///
    /// <para>A scrub declares no partitions — it only reads — so it runs BESIDE a drain, and a drain that
    /// committed and deleted its source while this blob was being verified would otherwise have a healthy,
    /// freshly-migrated blob recorded <c>missing</c>. A blob that moved under the check is left alone and
    /// answered as null: this pass has nothing true to say about it, and the next one will.</para>
    ///
    /// <para>The caller's snapshot is updated to match what was written, because that is what the job
    /// counts.</para></summary>
    private async Task<VerifyStatus?> StampAsync(
        Blob blob,
        VerifyStatus status,
        string? detail,
        Partition partition,
        CancellationToken ct,
        (string Kind, string Hash)? learnedHash = null)
    {
        var now = clock.UtcNow;

        var wrote = await uow.RunInTransactionAsync(
            innerCt => blobs.TryStampVerdictAsync(
                new BlobVerdict(
                    blob.Id,
                    blob.PartitionId,
                    blob.HolderNodeId,
                    blob.ProviderRef,
                    status,
                    detail,
                    now,
                    ProviderHash: learnedHash?.Hash,
                    ProviderHashKind: learnedHash?.Kind),
                innerCt),
            ct).ConfigureAwait(false);

        if (!wrote)
        {
            return ReportMoved(blob);
        }

        blob.LastVerifiedAt = now;
        blob.VerifyStatus = status;
        blob.VerifyDetail = detail;

        if (learnedHash is { } learned && blob.ProviderHashKind is null)
        {
            blob.ProviderHashKind = learned.Kind;
            blob.ProviderHash = learned.Hash;
        }

        Report(blob, status, detail, partition);
        return status;
    }

    /// <summary>The <c>size only</c> outcome: the object is there and the right length, and there was no
    /// comparable provider hash to say anything about its CONTENT.
    ///
    /// <para>So it must never clear a <see cref="VerifyStatus.HashMismatch"/>. A weekly size-only sweep that
    /// reset the one finding that matters would erase it from <c>psps integrity list</c> between an operator
    /// noticing and acting on it, and FS §8.2 makes remediation manual — nothing else is going to remember.
    /// Only a <c>full</c> pass, or a <c>metadata</c> pass with a comparable hash, has actually looked at the
    /// content and may clear it.</para>
    ///
    /// <para><see cref="VerifyStatus.Missing"/> and <see cref="VerifyStatus.SizeMismatch"/> ARE cleared,
    /// because existence and length are exactly what this check positively verified. The write is the same
    /// compare-and-update as every other verdict: the re-read decides what to say, the WHERE clause decides
    /// whether it is still this blob's to say.</para></summary>
    private async Task<VerifyStatus?> StampSizeOnlyAsync(Blob blob, Partition partition, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var status = VerifyStatus.Ok;
        string? detail = SizeOnly;
        var wrote = false;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                var current = await blobs.GetByIdAsync(blob.Id, innerCt).ConfigureAwait(false);
                if (current is null)
                {
                    // Deleted while it was being verified. There is nothing to report damage about.
                    return;
                }

                if (current.VerifyStatus == VerifyStatus.HashMismatch)
                {
                    status = VerifyStatus.HashMismatch;
                    detail = WithSizeOnlyNote(current.VerifyDetail);
                }

                wrote = await blobs.TryStampVerdictAsync(
                    new BlobVerdict(
                        blob.Id,
                        blob.PartitionId,
                        blob.HolderNodeId,
                        blob.ProviderRef,
                        status,
                        detail,
                        now),
                    innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        if (!wrote)
        {
            return ReportMoved(blob);
        }

        blob.LastVerifiedAt = now;
        blob.VerifyStatus = status;
        blob.VerifyDetail = detail;

        Report(blob, status, detail, partition);
        return status;
    }

    /// <summary>What a verdict about a row that is no longer the blob it was decided from comes to: nothing
    /// is written and nothing is claimed. The blob moved (an overwrite, a migration, a drain) or was deleted
    /// while it was being verified — an ordinary consequence of a sweep that takes no locks, not a fault — so
    /// this is Information, with the blob id alone.</summary>
    private VerifyStatus? ReportMoved(Blob blob)
    {
        log.LogInformation(
            "Blob {BlobId} moved or was deleted while it was being verified; the verdict was discarded rather than stamped onto the row",
            blob.Id);
        return null;
    }

    /// <summary>Keeps the mismatch's own detail — which names the two hashes — and records that the latest
    /// pass could only re-check the size. Idempotent: a sweep every week must not grow the note every
    /// week.</summary>
    private static string WithSizeOnlyNote(string? detail)
    {
        if (string.IsNullOrEmpty(detail))
        {
            return SizeOnlyNote;
        }

        return detail.EndsWith(SizeOnlyNote, StringComparison.Ordinal) ? detail : $"{detail} {SizeOnlyNote}";
    }

    private void Report(Blob blob, VerifyStatus status, string? detail, Partition partition)
    {
        if (status == VerifyStatus.Ok)
        {
            return;
        }

        // Ids and a partition NAME only: a blob's paths are user data and have no business in a log line.
        log.LogWarning(
            "Blob {BlobId} on partition {PartitionName} verified {VerifyStatus}: {VerifyDetail}",
            blob.Id,
            partition.Name,
            status,
            detail);
    }
}

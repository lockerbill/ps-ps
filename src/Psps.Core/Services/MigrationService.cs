using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>The entry point behind <c>POST /v1/files/migrate</c> and <c>psps migrate</c> (FS §9, §13): it
/// resolves what the caller named, refuses what cannot work before any job exists, and enqueues the
/// <c>migrate</c> job that does the moving.
///
/// <para>The checks here are the API's — a 404 for a path or a partition that is not there, a 400 for a
/// folder, for a blob that is already on the target and for a read-only or draining target, and a 503 for a
/// target that is disabled or unreachable. They are repeated inside <see cref="BlobMigrator"/> because
/// minutes pass between the enqueue and the run, and by then any of them may have stopped being true.</para>
///
/// <para>The job locks the HOLDER's live path, not the path the caller named: a migration writes at the
/// holder's location (DS §3.3), and when the named path is a dedup reference that is somewhere else entirely.
/// A trashed holder's slot is not a virtual path at all, so such a job locks nothing.</para></summary>
public sealed class MigrationService(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    JobService jobs)
{
    public async Task<Job> EnqueueMigrateAsync(VirtualPath path, string toPartitionIdOrName, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(toPartitionIdOrName);

        var node = await nodes.GetLiveByPathAsync(path, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"'{path}' does not exist.");

        if (node.Kind != NodeKind.File)
        {
            throw new ValidationException($"'{path}' is a folder; migrate moves one file's content.");
        }

        var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
        if (blob is null)
        {
            throw new NotFoundException($"'{path}' has no content to migrate.");
        }

        var target = await partitions.GetByIdOrNameAsync(toPartitionIdOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{toPartitionIdOrName}' does not exist.");

        if (string.Equals(target.Id, blob.PartitionId, StringComparison.Ordinal))
        {
            throw new ValidationException($"'{path}' is already on partition '{target.Name}'.");
        }

        // Same split as BlobMigrator's, so the pre-flight answer and the job's own are the same fact: a target
        // that is switched off or unreachable is a 503 the caller may retry, a read-only or draining one is a
        // 400 the caller has to change its mind about.
        if (target.State is PartitionState.Disabled or PartitionState.Unreachable)
        {
            throw new PartitionUnavailableException(target.Name, $"Partition '{target.Name}' is {target.State}.");
        }

        if (target.State != PartitionState.Active)
        {
            throw new ValidationException($"Partition '{target.Name}' is {target.State}; a migration target must be active.");
        }

        var holder = await nodes.GetByIdAsync(blob.HolderNodeId, ct).ConfigureAwait(false);
        var lockedPaths = holder is { State: not NodeState.Trashed }
            ? new[] { VirtualPath.Parse(holder.Path) }
            : [];

        foreach (var locked in lockedPaths)
        {
            await jobs.EnsureNotLockedAsync(locked, ct).ConfigureAwait(false);
        }

        return await jobs.EnqueueAsync(
            new EnqueueJob(
                JobKinds.Migrate,
                new MigrateParams(blob.Id, path.Value, target.Id, blob.Size),
                [blob.PartitionId, target.Id],
                lockedPaths),
            ct).ConfigureAwait(false);
    }
}

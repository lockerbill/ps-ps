using Psps.Core.Domain;
using Psps.Core.Jobs;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Core.Tests.Services;

/// <summary>Since M6 a move or a copy can answer with a JOB instead of a node (FS §3.3), so
/// <see cref="NamespaceService.MoveAsync"/> and <see cref="NamespaceService.CopyAsync"/> return a
/// <see cref="MoveOutcome"/>. Every test that predates folder jobs is about the SYNCHRONOUS half — a single
/// file, or a folder with nothing under it — and says so by going through these two shims, which insist on a
/// node and fail loudly if the operation turned out to be a job after all.
///
/// <para>The folder-job tests call the real methods and assert on <c>MoveOutcome.Job</c>.</para></summary>
internal static class NamespaceServiceTestExtensions
{
    public static async Task<NodeInfo> MoveNodeAsync(
        this NamespaceService names,
        VirtualPath from,
        VirtualPath to,
        bool overwrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);

        var outcome = await names.MoveAsync(from, to, overwrite, ct);
        return outcome.Node ?? throw new InvalidOperationException($"the move of '{from}' became job {outcome.Job?.Id}");
    }

    public static async Task<NodeInfo> CopyNodeAsync(
        this NamespaceService names,
        VirtualPath from,
        VirtualPath to,
        bool overwrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(names);

        var outcome = await names.CopyAsync(from, to, overwrite, ct);
        return outcome.Node ?? throw new InvalidOperationException($"the copy of '{from}' became job {outcome.Job?.Id}");
    }

    /// <summary>A folder move as a caller experiences it end to end: enqueue, run the job to completion, and
    /// report the destination. For tests whose subject is what the move DID, not that it was a job.</summary>
    public static async Task<NodeInfo> MoveAndRunAsync(
        this ServiceTestHarness harness,
        string from,
        string to,
        bool overwrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(harness);

        var outcome = await harness.Namespace.MoveAsync(VirtualPath.Parse(from), VirtualPath.Parse(to), overwrite, ct);
        await RunAsync(harness, outcome.Job, ct);
        return await harness.Namespace.StatAsync(VirtualPath.Parse(to), ct);
    }

    /// <inheritdoc cref="MoveAndRunAsync"/>
    public static async Task<NodeInfo> CopyAndRunAsync(
        this ServiceTestHarness harness,
        string from,
        string to,
        bool overwrite,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(harness);

        var outcome = await harness.Namespace.CopyAsync(VirtualPath.Parse(from), VirtualPath.Parse(to), overwrite, ct);
        await RunAsync(harness, outcome.Job, ct);
        return await harness.Namespace.StatAsync(VirtualPath.Parse(to), ct);
    }

    /// <inheritdoc cref="MoveAndRunAsync"/>
    public static async Task DeleteAndRunAsync(
        this ServiceTestHarness harness,
        string path,
        bool recursive,
        bool permanent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(harness);

        var outcome = await harness.Namespace.DeleteAsync(VirtualPath.Parse(path), recursive, permanent, ct);
        await RunAsync(harness, outcome.Job, ct);
    }

    private static async Task RunAsync(ServiceTestHarness harness, Job? enqueued, CancellationToken ct)
    {
        if (enqueued is null)
        {
            return;
        }

        var job = await harness.RunJobToCompletionAsync(enqueued.Id, ct);
        if (!string.Equals(job.Status, JobStatus.Succeeded, StringComparison.Ordinal))
        {
            throw new InvalidOperationException($"job {job.Id} ({job.Kind}) ended {job.Status}: {job.Error}");
        }
    }
}

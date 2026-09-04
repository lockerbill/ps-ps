using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Time;

namespace Psps.Core.Services;

/// <summary>Runs one partition's health check now (<c>POST /v1/partitions/{id}/health</c>, FS §4.3).</summary>
public interface IHealthProbe
{
    /// <summary>Checks the partition and returns it as stored after the check.</summary>
    Task<Partition> CheckAsync(string idOrName, CancellationToken ct);
}

/// <summary>The full FS §4.3 / DS §5.3 health check: on demand (<see cref="CheckAsync"/>, behind
/// <see cref="IHealthProbe"/>) and swept (<see cref="CheckAllAsync"/>) both call the provider, record the
/// outcome, refresh what it reports about the account, and run the consecutive-failure breaker that moves a
/// partition to <see cref="PartitionState.Unreachable"/> and restores it on recovery.
///
/// <para>Registered SCOPED — it depends on scoped repositories — so the breaker's failure counters cannot
/// live on the instance; they live in the singleton <see cref="HealthState"/> injected in instead.
/// <c>Psps.Server.Hosting.HealthCheckService</c> is the only caller of <see cref="CheckAllAsync"/>: the
/// scheduled sweep and the debounced on-demand channel each create their own DI scope per check.</para></summary>
public sealed class HealthService(
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    IClock clock,
    HealthState state,
    ILogger<HealthService> log,
    TimeSpan? timeout = null) : IHealthProbe
{
    private const int FailureThreshold = 3;

    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(30);

    /// <summary>Runs one check now, or returns the partition unchanged if it is <see cref="PartitionState.Disabled"/>
    /// — same rule as <see cref="CheckAllAsync"/>'s skip, applied to the on-demand path (<c>POST …/health</c>)
    /// too: a disabled partition is deliberately out of service, so probing it (and touching its failure
    /// counter) would tell an operator nothing they asked for.</summary>
    public async Task<Partition> CheckAsync(string idOrName, CancellationToken ct)
    {
        var partition = await partitions.GetByIdOrNameAsync(idOrName, ct).ConfigureAwait(false)
            ?? throw new NotFoundException($"Partition '{idOrName}' not found.");

        if (partition.State == PartitionState.Disabled)
        {
            return partition;
        }

        await CheckOneAsync(partition, ct).ConfigureAwait(false);

        return await partitions.GetByIdAsync(partition.Id, ct).ConfigureAwait(false) ?? partition;
    }

    /// <summary>Sweeps every partition whose <see cref="Partition.State"/> is not
    /// <see cref="PartitionState.Disabled"/>, each in its own try/catch so one partition's failure (or a bug
    /// in the check itself) never stops the rest — sequential is fine at ps-ps's scale (DS §5.3, IP M2
    /// step 6).</summary>
    public async Task CheckAllAsync(CancellationToken ct)
    {
        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);

        foreach (var partition in all)
        {
            if (partition.State == PartitionState.Disabled)
            {
                continue;
            }

            try
            {
                await CheckOneAsync(partition, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Health check failed unexpectedly for partition {Partition}", partition.Name);
            }
        }
    }

    /// <summary>One partition, one check, bounded by <see cref="_timeout"/> (default 30 s, contracts.md).
    /// Any failure — a provider exception, a bad <see cref="HealthResult"/>, a timeout, or even a
    /// factory/config problem resolving the adapter itself — is recorded as a failed check rather than
    /// thrown; only real caller cancellation (<paramref name="ct"/> itself, not the timeout) propagates.
    ///
    /// <para>The timeout bounds the awaited calls below (<c>adapters.GetAsync</c> awaiting a build already
    /// in flight, <c>CheckHealthAsync</c>, <c>GetQuotaAsync</c>) — not a hung factory build itself:
    /// <see cref="AdapterRegistry"/> always builds a NEW adapter with <see cref="CancellationToken.None"/>
    /// (deliberately, since that build's <c>Task</c> is shared by every concurrently racing caller), so a
    /// factory that never returns still leaves this check waiting past <see cref="_timeout"/> on the shared
    /// build task, cancelling only this caller's wait on it, not the build itself.</para></summary>
    private async Task CheckOneAsync(Partition partition, CancellationToken ct)
    {
        var now = clock.UtcNow;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(_timeout);

        try
        {
            var adapter = await adapters.GetAsync(partition, timeoutCts.Token).ConfigureAwait(false);
            var health = await adapter.CheckHealthAsync(timeoutCts.Token).ConfigureAwait(false);

            if (!health.Ok)
            {
                await RecordFailureAsync(partition, health.Error ?? "health check failed", authFailure: false, now, ct)
                    .ConfigureAwait(false);
                return;
            }

            // Not every adapter fills Quota in from CheckHealthAsync (DS §5 makes it optional there); ask
            // explicitly rather than leaving capacity to go stale forever.
            var quota = health.Quota ?? await adapter.GetQuotaAsync(timeoutCts.Token).ConfigureAwait(false);

            await partitions
                .RecordHealthAsync(partition.Id, ok: true, error: null, now, shrinkCapacityToUsed: false, authFailure: false, ct)
                .ConfigureAwait(false);
            await partitions.RecordQuotaAsync(partition.Id, quota.CapacityBytes, quota.UsedBytes, ct).ConfigureAwait(false);

            // FS §5.4 step 6: a capacity shrink recorded by a failed upload holds only until the next
            // SUCCESSFUL check. The provider has just answered with a real quota, so whatever ceiling that
            // upload inferred is now stale and must stop clamping the effective capacity.
            await partitions.ClearCapacityShrinkAsync(partition.Id, ct).ConfigureAwait(false);

            state.Reset(partition.Id);

            if (partition.State == PartitionState.Unreachable)
            {
                var restored = ParseState(partition.PreviousState) ?? PartitionState.Active;
                await partitions.SetStateAsync(partition.Id, restored, previousState: null, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The linked token tripped on the timeout budget, not the caller's own cancellation.
            await RecordFailureAsync(partition, $"health check timed out after {_timeout}", authFailure: false, now, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any failure counts, not only a StorageException: adapters.GetAsync can throw a factory/config
            // problem (e.g. an unknown provider kind) that is just as much a reason to mark the partition
            // unhealthy as a provider call failing outright.
            await RecordFailureAsync(partition, ex.Message, authFailure: ex is StorageAuthException, now, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Records the failed check, then runs the breaker (contracts.md "Health checks"):
    /// <paramref name="authFailure"/> or a third consecutive failure moves the partition straight to
    /// <see cref="PartitionState.Unreachable"/>, saving its current state to restore on recovery — never
    /// overwriting an already-saved <see cref="Partition.PreviousState"/> by re-checking a partition that is
    /// already <see cref="PartitionState.Unreachable"/>.</summary>
    private async Task RecordFailureAsync(Partition partition, string error, bool authFailure, DateTimeOffset now, CancellationToken ct)
    {
        await partitions.RecordHealthAsync(partition.Id, ok: false, error, now, shrinkCapacityToUsed: false, authFailure, ct)
            .ConfigureAwait(false);

        var failures = state.RecordFailure(partition.Id);

        if ((authFailure || failures >= FailureThreshold) && partition.State != PartitionState.Unreachable)
        {
            await partitions.SetStateAsync(partition.Id, PartitionState.Unreachable, EncodeState(partition.State), ct)
                .ConfigureAwait(false);
        }
    }

    private static string EncodeState(PartitionState state) => state.ToString().ToLowerInvariant();

    private static PartitionState? ParseState(string? text) =>
        text is not null && Enum.TryParse<PartitionState>(text, ignoreCase: true, out var parsed) ? parsed : null;
}

using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Jobs;

namespace Psps.Server.Hosting;

/// <summary>The scheduler's baseline store as the runner needs it: a singleton that opens (and closes) a DI
/// scope per call. <see cref="SchedulerService"/> outlives every request and must never hold a DbContext
/// between ticks — the same reason <see cref="ScopedJobRepository"/> exists. The key format and the value
/// encoding stay in Core's <see cref="SettingsSchedulerBaselineStore"/>; this type adds only the
/// scope.</summary>
internal sealed class ScopedSchedulerBaselineStore(IServiceScopeFactory scopeFactory) : ISchedulerBaselineStore
{
    public async Task<DateTimeOffset?> GetAsync(string entry, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await Inner(scope).GetAsync(entry, ct).ConfigureAwait(false);
    }

    public async Task SetAsync(string entry, DateTimeOffset lastTick, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await Inner(scope).SetAsync(entry, lastTick, ct).ConfigureAwait(false);
    }

    private static SettingsSchedulerBaselineStore Inner(AsyncServiceScope scope) =>
        new(scope.ServiceProvider.GetRequiredService<ISettingsRepository>());
}

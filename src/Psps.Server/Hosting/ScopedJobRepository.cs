using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Server.Hosting;

/// <summary>The dispatcher's own <see cref="IJobRepository"/>: a singleton that opens (and closes) a DI scope
/// per call, because the dispatcher outlives every request and must never hold a DbContext between polls.
/// Same pattern as the part-buffer service's scope-per-call lambdas in <c>PspsServer</c>.</summary>
internal sealed class ScopedJobRepository(IServiceScopeFactory scopeFactory) : IJobRepository
{
    public Task<Job?> GetByIdAsync(string id, CancellationToken ct) => InScopeAsync(repo => repo.GetByIdAsync(id, ct));

    public Task AddAsync(Job job, CancellationToken ct) => InScopeAsync(repo => repo.AddAsync(job, ct));

    public Task UpdateAsync(Job job, CancellationToken ct) => InScopeAsync(repo => repo.UpdateAsync(job, ct));

    public Task UpdateProgressAsync(string id, string? progressJson, string? checkpointJson, CancellationToken ct) =>
        InScopeAsync(repo => repo.UpdateProgressAsync(id, progressJson, checkpointJson, ct));

    public Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct) =>
        InScopeAsync(repo => repo.ListAsync(status, kind, cursor, limit, ct));

    public Task<IReadOnlyList<Job>> ListActiveAsync(CancellationToken ct) => InScopeAsync(repo => repo.ListActiveAsync(ct));

    public Task<IReadOnlyList<Job>> ListRunningAsync(CancellationToken ct) => InScopeAsync(repo => repo.ListRunningAsync(ct));

    public Task<int> CountActiveByKindAsync(string kind, CancellationToken ct) =>
        InScopeAsync(repo => repo.CountActiveByKindAsync(kind, ct));

    public Task<IReadOnlyList<JobCount>> CountByKindAndStatusAsync(CancellationToken ct) =>
        InScopeAsync(repo => repo.CountByKindAndStatusAsync(ct));

    /// <summary>Still atomic despite the per-call scope: the whole read-check-write runs inside the one
    /// `BEGIN IMMEDIATE` the scoped repository opens for it.</summary>
    public Task<Job?> TryTransitionAsync(string id, string fromStatus, string toStatus, Action<Job>? mutate, CancellationToken ct) =>
        InScopeAsync(repo => repo.TryTransitionAsync(id, fromStatus, toStatus, mutate, ct));

    private async Task<T> InScopeAsync<T>(Func<IJobRepository, Task<T>> work)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IJobRepository>()).ConfigureAwait(false);
    }

    private async Task InScopeAsync(Func<IJobRepository, Task> work)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<IJobRepository>()).ConfigureAwait(false);
    }
}

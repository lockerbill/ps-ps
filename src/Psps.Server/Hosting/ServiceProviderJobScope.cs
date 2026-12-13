using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Jobs;

namespace Psps.Server.Hosting;

/// <summary><see cref="IJobScope"/> over the DI container (DS §8.9): one DI scope, held for the whole run of
/// one job, so a handler gets its own repositories, services and DbContext and never shares them with the
/// dispatcher loop or with another job.</summary>
internal sealed class ServiceProviderJobScope : IJobScope
{
    private readonly AsyncServiceScope _scope;

    public ServiceProviderJobScope(IServiceScopeFactory scopeFactory)
    {
        ArgumentNullException.ThrowIfNull(scopeFactory);
        _scope = scopeFactory.CreateAsyncScope();
    }

    public IJobRepository Jobs => _scope.ServiceProvider.GetRequiredService<IJobRepository>();

    /// <summary>Handlers register themselves as <see cref="IJobHandler"/>; the kind is a property on the
    /// handler rather than a DI key so one registration serves both the dispatcher's lookup and any code that
    /// wants to enumerate what this build can run.</summary>
    public IJobHandler? Resolve(string kind) =>
        _scope.ServiceProvider.GetServices<IJobHandler>()
            .FirstOrDefault(h => string.Equals(h.Kind, kind, StringComparison.Ordinal));

    /// <summary>Stamps the scoped <see cref="CurrentJob"/> holder, which is how the <see cref="JobService"/>
    /// resolved from this same scope knows to skip this job's own path locks.</summary>
    public void SetCurrentJob(Job job) => _scope.ServiceProvider.GetRequiredService<CurrentJob>().Job = job;

    public ValueTask DisposeAsync() => _scope.DisposeAsync();
}

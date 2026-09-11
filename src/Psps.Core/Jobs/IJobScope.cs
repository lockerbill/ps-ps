using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Core.Jobs;

/// <summary>A unit of scoped services for one dispatcher operation (DS §8.9). <c>Psps.Core</c> must not
/// reference a DI container, so the dispatcher asks for a scope through this interface and the server
/// implements it over <c>IServiceScopeFactory</c>; Core's own tests implement it over their fakes.
///
/// <para>Each running job gets one of these for its whole run, which is what keeps a long job's DbContext off
/// the polling loop and out of every other job's way.</para></summary>
public interface IJobScope : IAsyncDisposable
{
    IJobRepository Jobs { get; }

    /// <summary>The handler registered for <paramref name="kind"/>, or null when nothing implements it.</summary>
    IJobHandler? Resolve(string kind);

    /// <summary>Tells the scope which job its work belongs to, before the handler runs. Everything resolved
    /// from the scope then knows it is that job — which is how a handler gets past its own path locks
    /// (<see cref="CurrentJob"/>).</summary>
    void SetCurrentJob(Job job);
}

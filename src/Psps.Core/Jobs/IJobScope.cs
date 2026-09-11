using Psps.Core.Abstractions.Index;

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
}

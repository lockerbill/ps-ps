using Psps.Core.Domain;

namespace Psps.Core.Jobs;

/// <summary>Which job, if any, the work on this scope belongs to. A SCOPED holder: the dispatcher sets it on
/// a running job's scope (through <see cref="IJobScope.SetCurrentJob"/>) and it stays null on every request
/// scope.
///
/// <para>It exists for one rule: a job's handler must not be blocked by its OWN path locks. A folder job locks
/// the subtree it is rewriting precisely so that nobody else writes there — including, without this, itself
/// (<see cref="JobService.EnsureNotLockedAsync"/>).</para></summary>
public sealed class CurrentJob
{
    public Job? Job { get; set; }
}

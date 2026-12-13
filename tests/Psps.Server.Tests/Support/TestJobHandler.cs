using Psps.Core.Jobs;

namespace Psps.Server.Tests.Support;

/// <summary>A job kind that only exists in the tests, so the jobs API and CLI can be exercised end to end
/// before any real handler exists. The test builds ONE instance, registers it through
/// <c>PspsFactoryOptions.ConfigureServices</c>, and swaps <see cref="Body"/> per test — no static state, so
/// two test classes running in parallel never see each other's handler.</summary>
internal sealed class TestJobHandler(string kind) : IJobHandler
{
    public const string TestKind = "test-kind";

    public string Kind { get; } = kind;

    /// <summary>What <see cref="RunAsync"/> runs. Set it before enqueueing.</summary>
    public Func<JobContext, CancellationToken, Task> Body { get; set; } = (_, _) => Task.CompletedTask;

    public Task RunAsync(JobContext ctx, CancellationToken ct) => Body(ctx, ct);
}

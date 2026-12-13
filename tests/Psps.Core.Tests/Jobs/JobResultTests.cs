using FluentAssertions;
using Psps.Core.Jobs;
using Psps.Core.Tests.Fakes;
using Psps.Core.Tests.Services;

namespace Psps.Core.Tests.Jobs;

/// <summary>A handler's REPORT (DS §8.9): <c>ctx.SetResult(...)</c> is recorded in <c>jobs.result_json</c> by
/// the dispatcher's <c>running → succeeded</c> write, so a finished rescan or scrub can say what it did
/// without inventing a table of its own. A job that did not succeed has no result.</summary>
public sealed class JobResultTests
{
    private const string Kind = "test-result-job";

    private static EnqueueJob Request() => new(Kind, new { }, [], []);

    [Fact]
    public async Task A_handler_that_sets_a_result_has_it_recorded_when_it_succeeds()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (jobContext, _) =>
        {
            jobContext.SetResult(new { a = 1 });
            return Task.CompletedTask;
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, ct);

        finished.Status.Should().Be(JobStatus.Succeeded);
        finished.ResultJson.Should().Be("""{"a":1}""");
    }

    [Fact]
    public async Task The_last_result_a_handler_sets_is_the_one_that_is_recorded()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (jobContext, _) =>
        {
            jobContext.SetResult(new { done = 1 });
            jobContext.SetResult(new { done = 2 });
            return Task.CompletedTask;
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, ct);

        finished.ResultJson.Should().Be("""{"done":2}""");
    }

    [Fact]
    public async Task A_handler_that_sets_nothing_leaves_the_result_null()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (_, _) => Task.CompletedTask));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, ct);

        finished.Status.Should().Be(JobStatus.Succeeded);
        finished.ResultJson.Should().BeNull();
    }

    [Fact]
    public async Task A_failing_handler_leaves_the_result_null_even_if_it_set_one()
    {
        using var harness = new ServiceTestHarness();
        var ct = TestContext.Current.CancellationToken;
        harness.Handlers.Add(new FakeJobHandler(Kind, (jobContext, _) =>
        {
            jobContext.SetResult(new { a = 1 });
            throw new InvalidOperationException("boom");
        }));

        var job = await harness.Jobs.EnqueueAsync(Request(), ct);
        var finished = await harness.RunJobToCompletionAsync(job.Id, ct);

        finished.Status.Should().Be(JobStatus.Failed);
        finished.ResultJson.Should().BeNull("a result is what a job ACHIEVED; a failed job achieved nothing");
    }
}

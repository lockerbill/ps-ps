using Amazon.S3;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.S3;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>Disposing an S3 adapter gives back the Polly pipeline it built, not just the SDK client (carried
/// from the M7 close-out). The pipeline owns this partition's concurrency limiter — a timer and the queue of
/// callers waiting on it — and an adapter is built per partition, rebuilt whenever a partition's
/// configuration changes and disposed by the registry, so a pipeline that is never released leaks once per
/// rebuild for the life of the process.
///
/// <para>No network and no Docker: what is under test is the adapter's own lifetime, and the fake client is
/// never reached.</para></summary>
public sealed class S3PipelineDisposeTests
{
    private static readonly ProviderPath Path = ProviderPath.Parse("dir/file.bin");

    [Fact]
    public async Task Disposing_the_adapter_disposes_its_pipeline()
    {
        var adapter = S3ErrorMappingTests.Adapter(Substitute.For<IAmazonS3>());

        await adapter.DisposeAsync();

        var act = async () => await adapter.StatAsync(Path, CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>("a disposed pipeline holds no limiter to run work through");
    }

    [Fact]
    public async Task Disposing_twice_is_a_no_op()
    {
        var adapter = S3ErrorMappingTests.Adapter(Substitute.For<IAmazonS3>());

        await adapter.DisposeAsync();
        var again = async () => await adapter.DisposeAsync();

        await again.Should().NotThrowAsync();
    }

    /// <summary>The pipeline on its own: work goes through it until it is disposed, and never afterwards.</summary>
    [Fact]
    public async Task The_pipeline_runs_work_until_it_is_disposed()
    {
        var pipeline = new S3Pipeline(
            new S3ResilienceOptions(MaxAttempts: 1, TimeSpan.Zero, TimeSpan.Zero, ConcurrencyLimit: 2, BreakerFailures: 1000, S3ErrorMappingTests.MinBreakDuration));

        (await pipeline.ExecuteAsync(_ => Task.FromResult(7), retry: false, "probe", CancellationToken.None)).Should().Be(7);
        pipeline.IsDisposed.Should().BeFalse();

        pipeline.Dispose();

        pipeline.IsDisposed.Should().BeTrue();
        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(7), retry: false, "probe", CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}

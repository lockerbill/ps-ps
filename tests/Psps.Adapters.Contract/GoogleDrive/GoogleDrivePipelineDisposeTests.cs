using FluentAssertions;
using Psps.Adapters.Contract.Http;
using Psps.Adapters.GoogleDrive;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.GoogleDrive;

/// <summary>Disposing a Drive adapter gives back the Polly pipeline it built, not just the Drive client
/// (carried from the M7 close-out). The pipeline owns this PARTITION's concurrency limiter; the token bucket
/// above it is the registry's, shared by every partition on the same OAuth client, and must survive.</summary>
public sealed class GoogleDrivePipelineDisposeTests
{
    private static readonly ProviderPath Path = ProviderPath.Parse("dir/file.bin");

    [Fact]
    public async Task Disposing_the_adapter_disposes_its_pipeline()
    {
        var handler = new ScriptedHandler().WithToken();
        var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DisposeAsync();

        var act = async () => await adapter.StatAsync(Path, CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>("a disposed pipeline holds no limiter to run work through");
    }

    [Fact]
    public async Task Disposing_twice_is_a_no_op()
    {
        var handler = new ScriptedHandler().WithToken();
        var adapter = GoogleDriveTestClient.Adapter(handler);

        await adapter.DisposeAsync();
        var again = async () => await adapter.DisposeAsync();

        await again.Should().NotThrowAsync();
    }

    /// <summary>The shared token bucket is NOT the adapter's to dispose: two partitions on one OAuth client
    /// share it, so one of them shutting down must leave the other's quota intact.</summary>
    [Fact]
    public async Task The_shared_rate_limiter_survives_the_adapter_that_borrowed_it()
    {
        using var shared = GoogleDriveTestClient.Limiter();
        var handler = new ScriptedHandler().WithToken();
        var adapter = GoogleDriveTestClient.Adapter(handler, limiter: shared);

        await adapter.DisposeAsync();

        var survivor = new GoogleDrivePipeline(GoogleDriveTestClient.NoResilience, shared);
        (await survivor.ExecuteAsync(_ => Task.FromResult(7), retry: false, "probe", CancellationToken.None)).Should().Be(7);
        survivor.Dispose();
    }

    [Fact]
    public async Task The_pipeline_runs_work_until_it_is_disposed()
    {
        using var shared = GoogleDriveTestClient.Limiter();
        var pipeline = new GoogleDrivePipeline(GoogleDriveTestClient.NoResilience, shared);

        (await pipeline.ExecuteAsync(_ => Task.FromResult(7), retry: false, "probe", CancellationToken.None)).Should().Be(7);
        pipeline.IsDisposed.Should().BeFalse();

        pipeline.Dispose();

        pipeline.IsDisposed.Should().BeTrue();
        var act = async () => await pipeline.ExecuteAsync(_ => Task.FromResult(7), retry: false, "probe", CancellationToken.None);
        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}

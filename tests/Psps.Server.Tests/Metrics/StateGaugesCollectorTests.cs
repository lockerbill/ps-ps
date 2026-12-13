using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Services;
using Psps.Server.Metrics;
using Psps.Server.Tests.Support;

namespace Psps.Server.Tests.Metrics;

/// <summary>The gauge refresh's cost (DS §13): concurrent scrapes share one refresh, and a refresh inside
/// <see cref="StateGaugesCollector.CacheFor"/> asks the index nothing. The cache runs on <c>IClock</c>, so a
/// test moves it without waiting.</summary>
public sealed class StateGaugesCollectorTests : IAsyncDisposable
{
    private readonly FakeClock _clock = new();
    private readonly IPartitionRepository _partitions = Substitute.For<IPartitionRepository>();
    private readonly ServiceProvider _services;
    private readonly StateGaugesCollector _collector;

    public StateGaugesCollectorTests()
    {
        _partitions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<Partition>>([]));
        var jobs = Substitute.For<IJobRepository>();
        jobs.CountByKindAndStatusAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<JobCount>>([]));
        var uploads = Substitute.For<IUploadRepository>();

        _services = new ServiceCollection()
            .AddScoped(_ => _partitions)
            .AddScoped(_ => jobs)
            .AddScoped(_ => uploads)
            .BuildServiceProvider();

        var partBuffer = new PartBufferService(
            Path.Combine(Path.GetTempPath(), "psps-tests", "gauges"),
            Substitute.For<IPspsSettings>(),
            _ => Task.FromResult(0L),
            (_, _) => Task.FromResult(false));

        _collector = new StateGaugesCollector(
            _services.GetRequiredService<IServiceScopeFactory>(),
            partBuffer,
            new PrometheusPspsMetrics(),
            NullLogger<StateGaugesCollector>.Instance,
            _clock);
    }

    public ValueTask DisposeAsync() => _services.DisposeAsync();

    [Fact]
    public async Task Concurrent_scrapes_share_one_refresh()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _partitions.GetAllAsync(Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await release.Task;
            return (IReadOnlyList<Partition>)[];
        });

        var scrapes = Enumerable.Range(0, 10).Select(_ => Task.Run(() => _collector.RefreshAsync(ct), ct)).ToArray();
        await Task.Delay(50, ct);
        release.SetResult();
        await Task.WhenAll(scrapes);

        await _partitions.Received(1).GetAllAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_refresh_inside_the_cache_window_runs_no_query()
    {
        var ct = TestContext.Current.CancellationToken;
        await _collector.RefreshAsync(ct);

        _clock.Advance(StateGaugesCollector.CacheFor - TimeSpan.FromSeconds(1));
        await _collector.RefreshAsync(ct);
        await _partitions.Received(1).GetAllAsync(Arg.Any<CancellationToken>());

        _clock.Advance(TimeSpan.FromSeconds(1));
        await _collector.RefreshAsync(ct);
        await _partitions.Received(2).GetAllAsync(Arg.Any<CancellationToken>());
    }
}

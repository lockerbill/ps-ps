using System.Runtime.CompilerServices;
using FluentAssertions;
using NSubstitute;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Adapters;

/// <summary><c>psps_provider_requests_total</c>'s outcome rules (DS §13, ADR-0033): one adapter call is one
/// request; a cancellation counts only when the caller did not ask for it, and then as
/// <c>unavailable</c> (a provider timeout surfacing as a <see cref="TaskCanceledException"/>); a listing is
/// counted once, when its enumeration ends.</summary>
public sealed class MeteredAdapterTests
{
    private const string Provider = "localfs";
    private const string Partition = "p1";

    private static readonly ProviderPath Path = ProviderPath.Parse("vol/dir/a.bin");

    private readonly IStorageAdapter _inner = Substitute.For<IStorageAdapter>();
    private readonly RecordingPspsMetrics _metrics = new();

    private MeteredAdapter Metered => new(_inner, _metrics, Provider, Partition);

    [Fact]
    public async Task A_cancellation_the_caller_asked_for_is_not_counted()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _inner.StatAsync(Path, cts.Token).Returns<ObjectInfo?>(_ => throw new OperationCanceledException(cts.Token));

        var act = () => Metered.StatAsync(Path, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _metrics.ProviderRequests.Should().BeEmpty("the caller gave up; the provider never answered");
    }

    /// <summary>An <c>HttpClient</c> timeout surfaces as a <see cref="TaskCanceledException"/> while the
    /// caller's own token is still live: the provider did not answer in time, which is what
    /// <c>unavailable</c> means.</summary>
    [Fact]
    public async Task A_cancellation_the_caller_did_not_ask_for_counts_as_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        _inner.StatAsync(Path, ct).Returns<ObjectInfo?>(_ => throw new TaskCanceledException("The request timed out."));

        var act = () => Metered.StatAsync(Path, ct);

        await act.Should().ThrowAsync<TaskCanceledException>("the exception still reaches the caller unchanged");
        _metrics.ProviderRequests.Should().Equal((Provider, Partition, PspsMetricValues.Unavailable));
    }

    [Fact]
    public async Task A_session_part_timed_out_by_the_provider_counts_as_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var session = Substitute.For<IUploadSession>();
        session.WritePartAsync(1, Arg.Any<Stream>(), 3, ct).Returns<PartResult>(_ => throw new TaskCanceledException("timed out"));
        _inner.BeginUploadAsync(Path, 3, Arg.Any<PutOptions>(), ct).Returns(session);

        var metered = await Metered.BeginUploadAsync(Path, 3, new PutOptions(), ct);
        var act = () => metered.WritePartAsync(1, new MemoryStream([1, 2, 3]), 3, ct);

        await act.Should().ThrowAsync<TaskCanceledException>();
        _metrics.ProviderRequests.Should().Equal(
            (Provider, Partition, PspsMetricValues.Ok),
            (Provider, Partition, PspsMetricValues.Unavailable));
    }

    /// <summary>Carry 31's ruling: a consumer that stops reading after the first item (and throws) has had
    /// every page it asked for answered, so the listing is one <c>ok</c> — not an error, and not two
    /// counts.</summary>
    [Fact]
    public async Task A_listing_abandoned_by_its_consumer_counts_ok_once()
    {
        var ct = TestContext.Current.CancellationToken;
        _inner.ListAsync(Path, true, Arg.Any<CancellationToken>()).Returns(Items(failAfter: null, ct));

        var act = async () =>
        {
            await foreach (var _ in Metered.ListAsync(Path, recursive: true, ct))
            {
                throw new InvalidOperationException("the consumer gives up");
            }
        };

        await act.Should().ThrowAsync<InvalidOperationException>();
        _metrics.ProviderRequests.Should().Equal((Provider, Partition, PspsMetricValues.Ok));
    }

    [Fact]
    public async Task A_listing_that_fails_mid_enumeration_counts_its_failure()
    {
        var ct = TestContext.Current.CancellationToken;
        _inner.ListAsync(Path, true, Arg.Any<CancellationToken>())
            .Returns(Items(failAfter: new StorageUnavailableException(Provider, "page 2 failed"), ct));

        var act = async () =>
        {
            await foreach (var _ in Metered.ListAsync(Path, recursive: true, ct))
            {
            }
        };

        await act.Should().ThrowAsync<StorageUnavailableException>();
        _metrics.ProviderRequests.Should().Equal((Provider, Partition, PspsMetricValues.Unavailable));
    }

    [Fact]
    public async Task A_listing_cut_by_a_provider_timeout_counts_as_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        _inner.ListAsync(Path, true, Arg.Any<CancellationToken>())
            .Returns(Items(failAfter: new TaskCanceledException("timed out"), ct));

        var act = async () =>
        {
            await foreach (var _ in Metered.ListAsync(Path, recursive: true, ct))
            {
            }
        };

        await act.Should().ThrowAsync<TaskCanceledException>();
        _metrics.ProviderRequests.Should().Equal((Provider, Partition, PspsMetricValues.Unavailable));
    }

    [Fact]
    public async Task Not_found_counts_ok()
    {
        var ct = TestContext.Current.CancellationToken;
        _inner.StatAsync(Path, ct).Returns<ObjectInfo?>(_ => throw new StorageNotFoundException(Provider, "gone"));

        var act = () => Metered.StatAsync(Path, ct);

        await act.Should().ThrowAsync<StorageNotFoundException>();
        _metrics.ProviderRequests.Should().Equal((Provider, Partition, PspsMetricValues.Ok));
    }

    /// <summary>Two items, then either the end of the listing or <paramref name="failAfter"/>.</summary>
    private static async IAsyncEnumerable<ObjectInfo> Items(Exception? failAfter, [EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 0; i < 2; i++)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return new ObjectInfo(ProviderPath.Parse($"vol/dir/{i}.bin"), new ProviderRef("{}"), false, i, null, null, null, null, null);
        }

        if (failAfter is not null)
        {
            throw failAfter;
        }
    }
}

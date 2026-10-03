using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>What Core reports through <see cref="IPspsMetrics"/> (DS §13, M11.6): client bytes accepted into
/// a partition — counted once, when they are really there — and the outcome of every adapter call the
/// registry-issued adapter makes, labelled by the partition's NAME and provider kind.</summary>
public sealed class TransferMeteringTests
{
    private static BeginUploadRequest BeginRequest(long size) =>
        new(VirtualPath.Parse("/vol/dir/session.bin"), size, null, null, null, null, false, "k_test", "rest");

    [Fact]
    public async Task A_single_shot_upload_counts_its_bytes_in_to_the_partition_it_landed_on()
    {
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        await TestSupport.UploadAsync(harness, "/vol/dir/a.bin", RandomNumberGenerator.GetBytes(1000));

        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(1000);
        harness.Metrics.Bytes(PspsMetricValues.Out, "p1").Should().Be(0, "an upload serves nothing out");
    }

    [Fact]
    public async Task A_rejected_upload_counts_nothing_in()
    {
        using var harness = new ServiceTestHarness();
        harness.AddPartition("p1");

        var act = () => TestSupport.UploadAsync(
            harness, "/vol/dir/bad.bin", RandomNumberGenerator.GetBytes(100), expectedSha256: new string('0', 64));

        await act.Should().ThrowAsync<ChecksumMismatchException>();
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(0, "the bytes were refused and the temp object deleted");
    }

    [Fact]
    public async Task Session_parts_count_when_they_are_forwarded_not_when_they_are_buffered()
    {
        using var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = 4;
        harness.AddPartition("p1");
        var content = RandomNumberGenerator.GetBytes(10);
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(content.Length), ct);

        await harness.Sessions.WritePartAsync(begun.UploadId, 1, new MemoryStream(content[0..4]), 4, ct);
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(4);

        // Part 3 arrives early: it goes to the part buffer, not to the partition.
        var early = await harness.Sessions.WritePartAsync(begun.UploadId, 3, new MemoryStream(content[8..10]), 2, ct);
        early.Buffered.Should().BeTrue();
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(4, "a buffered part has not reached the partition yet");

        // Part 2 is forwarded, and the buffered part 3 is drained behind it.
        await harness.Sessions.WritePartAsync(begun.UploadId, 2, new MemoryStream(content[4..8]), 4, ct);
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(10);

        // A resend of a part already forwarded is idempotent and is not counted twice.
        await harness.Sessions.WritePartAsync(begun.UploadId, 1, new MemoryStream(content[0..4]), 4, ct);
        await harness.Sessions.CompleteAsync(begun.UploadId, null, ct);
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(10);
    }

    [Theory]
    [InlineData("none", PspsMetricValues.Ok)]
    [InlineData("not-found", PspsMetricValues.Ok)]
    [InlineData("rate-limited", PspsMetricValues.Throttled)]
    [InlineData("unavailable", PspsMetricValues.Unavailable)]
    [InlineData("auth", PspsMetricValues.Error)]
    [InlineData("conflict", PspsMetricValues.Error)]
    [InlineData("io", PspsMetricValues.Error)]
    public async Task Every_adapter_call_is_counted_with_the_outcome_its_exception_type_implies(string failure, string outcome)
    {
        Exception? thrown = failure switch
        {
            "none" => null,
            "not-found" => new StorageNotFoundException("fake", "gone"),
            "rate-limited" => new StorageRateLimitedException("fake", "slow down"),
            "unavailable" => new StorageUnavailableException("fake", "down"),
            "auth" => new StorageAuthException("fake", "revoked"),
            "conflict" => new StorageConflictException("fake", "exists"),
            _ => new IOException("disk"),
        };

        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).ThrowOn = (op, _) => op == "stat" ? thrown : null;
        var adapter = await harness.Registry.GetAsync(partition, TestContext.Current.CancellationToken);

        try
        {
            await adapter.StatAsync(ProviderPath.Parse("vol/x"), TestContext.Current.CancellationToken);
        }
        catch (Exception ex) when (ex == thrown)
        {
        }

        harness.Metrics.ProviderRequests.Should().ContainSingle()
            .Which.Should().Be(("fake", "p1", outcome));
    }

    /// <summary>Only a cancellation the caller asked for goes uncounted; one the caller did not ask for (a
    /// provider timeout) is <c>unavailable</c> (ADR-0033, <c>MeteredAdapterTests</c>).</summary>
    [Fact]
    public async Task A_cancelled_call_is_not_counted_as_a_provider_answer()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        harness.AdapterFor(partition).ThrowOn = (op, _) => op == "stat" ? new OperationCanceledException(cts.Token) : null;
        var adapter = await harness.Registry.GetAsync(partition, TestContext.Current.CancellationToken);
        await cts.CancelAsync();

        var act = () => adapter.StatAsync(ProviderPath.Parse("vol/x"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        harness.Metrics.ProviderRequests.Should().BeEmpty("the caller gave up; the provider never answered");
    }

    [Fact]
    public async Task A_listing_is_one_request_whose_outcome_is_known_only_when_the_enumeration_ends()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1");
        harness.AdapterFor(partition).ThrowOn = (op, _) => op == "list" ? new StorageUnavailableException("fake", "down") : null;
        var adapter = await harness.Registry.GetAsync(partition, TestContext.Current.CancellationToken);

        var act = async () =>
        {
            await foreach (var _ in adapter.ListAsync(ProviderPath.Parse("vol"), recursive: true, TestContext.Current.CancellationToken))
            {
            }
        };

        await act.Should().ThrowAsync<StorageUnavailableException>();
        harness.Metrics.ProviderRequests.Should().ContainSingle()
            .Which.Should().Be(("fake", "p1", PspsMetricValues.Unavailable));
    }

    [Fact]
    public async Task Upload_session_calls_are_counted_against_the_session_partition()
    {
        using var harness = new ServiceTestHarness();
        harness.Settings.Current.Upload.PartSize = 4;
        var partition = harness.AddPartition("p1");
        var ct = TestContext.Current.CancellationToken;

        var begun = await harness.Sessions.BeginAsync(BeginRequest(4), ct);
        harness.AdapterFor(partition).ThrowOn = (op, _) => op == "write-part" ? new StorageRateLimitedException("fake", "slow down") : null;

        var act = () => harness.Sessions.WritePartAsync(begun.UploadId, 1, new MemoryStream(new byte[4]), 4, ct);

        await act.Should().ThrowAsync<StorageRateLimitedException>();
        harness.Metrics.Requests("p1", PspsMetricValues.Throttled).Should().Be(1, "the part write is a provider call of its own");
        harness.Metrics.Bytes(PspsMetricValues.In, "p1").Should().Be(0);
    }
}

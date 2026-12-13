using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>The shared candidate loop (DS §6.1 steps 3-4, FS §5.4 steps 5-6) that both the single-shot and
/// the resumable pipeline place through.</summary>
public sealed class UploadPreparerTests
{
    private static PrepareRequest Request(
        long? size,
        Func<Prepared, CancellationToken, Task<object?>>? preflight = null,
        string? partitionOverride = null) =>
        new(VirtualPath.Parse("/vol/dir/file.bin"), size, partitionOverride, ReservationService.OwnerKindUpload, "u_test", preflight);

    [Fact]
    public async Task PrepareAsync_with_an_unknown_size_takes_the_first_candidate_and_reserves_nothing()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);

        var prepared = await harness.Preparer.PrepareAsync(Request(size: null), TestContext.Current.CancellationToken);

        prepared.Partition.Id.Should().Be(partition.Id);
        prepared.Reservation.Should().BeNull("FS §5.5: an upload whose length is unknown reserves no space");
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        prepared.TempPath.Value.Should().StartWith("vol/dir/.psps-upload-").And.EndWith("-file.bin");
        harness.AdapterFor(partition).Calls.Should().Contain("ensure-folder vol/dir");
    }

    [Fact]
    public async Task PrepareAsync_with_a_known_size_reserves_it_for_the_named_owner()
    {
        using var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);

        var prepared = await harness.Preparer.PrepareAsync(Request(size: 400), TestContext.Current.CancellationToken);

        prepared.Reservation.Should().NotBeNull();
        prepared.Reservation!.Bytes.Should().Be(400);
        prepared.Reservation.OwnerKind.Should().Be(ReservationService.OwnerKindUpload);
        prepared.Reservation.OwnerId.Should().Be("u_test", "DS §3.3 only keeps an upload reservation whose owning row still exists");
        partition.ReservedBytes.Should().Be(400);
    }

    [Fact]
    public async Task PrepareAsync_falls_back_to_the_next_candidate_when_the_preflight_reports_a_full_provider()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var seen = new List<string>();
        var prepared = await harness.Preparer.PrepareAsync(
            Request(
                size: 100,
                preflight: (candidate, _) =>
                {
                    seen.Add(candidate.Partition.Name);
                    return candidate.Partition.Id == partition1.Id
                        ? throw new StorageQuotaExceededException("fake1", "account is full")
                        : Task.FromResult<object?>("session-for-" + candidate.Partition.Name);
                }),
            TestContext.Current.CancellationToken);

        seen.Should().Equal("p1", "p2");
        prepared.Partition.Id.Should().Be(partition2.Id);
        prepared.PreflightResult.Should().Be("session-for-p2");

        // The rejected candidate keeps nothing: its reservation is gone and its capacity is shrunk to what is
        // already used so placement stops offering space the provider denies.
        partition1.ReservedBytes.Should().Be(0);
        partition1.HealthOk.Should().BeFalse();
        partition1.CapacityShrunkBytes.Should().Be(0);
        partition2.ReservedBytes.Should().Be(100);
        harness.Index.Reservations.Values.Should().ContainSingle().Which.PartitionId.Should().Be(partition2.Id);
    }

    [Fact]
    public async Task PrepareAsync_does_not_fall_back_on_an_auth_failure_but_still_records_it()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var seen = new List<string>();
        var act = () => harness.Preparer.PrepareAsync(
            Request(
                size: 100,
                preflight: (candidate, _) =>
                {
                    seen.Add(candidate.Partition.Name);
                    throw new StorageAuthException("fake1", "token expired");
                }),
            TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<StorageAuthException>();

        seen.Should().ContainSingle("FS §5.4 makes only capacity and availability failures fallback candidates")
            .Which.Should().Be("p1");
        partition1.HealthOk.Should().BeFalse();
        partition1.AuthFailure.Should().BeTrue();
        partition1.CapacityShrunkBytes.Should().BeNull("an auth failure says nothing about capacity");
        partition1.ReservedBytes.Should().Be(0);
        partition2.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue();
        enqueued.Should().Be(partition1.Id);
    }

    [Fact]
    public async Task PrepareAsync_throws_InsufficientStorage_listing_every_candidate_that_refused()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var act = () => harness.Preparer.PrepareAsync(
            Request(size: 100, preflight: (_, _) => throw new StorageQuotaExceededException("fake", "full")),
            TestContext.Current.CancellationToken);

        var thrown = (await act.Should().ThrowAsync<InsufficientStorageException>()).Which;
        thrown.Details.Should().ContainKey("rejected");
        ((List<object?>)thrown.Details!["rejected"]!).Should().HaveCount(2);
        harness.Index.Reservations.Should().BeEmpty();
    }
}

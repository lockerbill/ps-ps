using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Services;

// A local name for the domain record: the sibling Psps.Core.Upload namespace (ChunkAligner,
// KeyedAsyncLock) is a member of the enclosing Psps.Core namespace, so an unqualified "Upload"
// here would resolve to THAT namespace, not this type — enclosing-scope namespace members are
// checked before using directives. The alias changes nothing about the type itself (still
// Psps.Core.Domain.Upload everywhere else); it just gives this file a name that does not collide.
using UploadRow = Psps.Core.Domain.Upload;

namespace Psps.Core.Tests.Services;

public sealed class ReservationServiceTests
{
    [Fact]
    public async Task TryReserveAsync_records_the_reservation_and_bumps_reserved_bytes()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);

        var reservation = await harness.Reservations.TryReserveAsync(
            partition, 400, ReservationService.OwnerKindRequest, null, TestContext.Current.CancellationToken);

        reservation.Should().NotBeNull();
        reservation!.OwnerKind.Should().Be("request");
        reservation.OwnerId.Should().BeNull();
        reservation.PartitionId.Should().Be(partition.Id);
        harness.Index.Reservations.Should().ContainSingle();
        partition.ReservedBytes.Should().Be(400);
    }

    [Fact]
    public async Task ReleaseAsync_removes_the_reservation_and_gives_the_bytes_back()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);
        var ct = TestContext.Current.CancellationToken;

        var reservation = await harness.Reservations.TryReserveAsync(partition, 400, ReservationService.OwnerKindRequest, null, ct);
        await harness.Reservations.ReleaseAsync(reservation!, ct);

        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);

        // Idempotent: startup reconciliation and the upload path's best-effort release can both fire.
        await harness.Reservations.ReleaseAsync(reservation!, ct);
        partition.ReservedBytes.Should().Be(0);
    }

    [Theory]
    // headroomBytes wins when it is the larger of the two.
    [InlineData(1000, 300, 0d, 300L)]
    // headroomPercent wins: 10 % of 1000 = 100 > 50.
    [InlineData(1000, 50, 10d, 100L)]
    [InlineData(1000, 0, 0d, 0L)]
    public void HeadroomBytesFor_takes_the_larger_of_the_absolute_and_percentage_headroom(
        long capacity,
        long headroomBytes,
        double headroomPercent,
        long expected)
    {
        var partition = Partition(capacity, headroomBytes, headroomPercent);

        ReservationService.HeadroomBytesFor(partition).Should().Be(expected);
    }

    [Fact]
    public void HeadroomBytesFor_is_zero_when_the_capacity_is_unknown()
    {
        // A percentage of "unlimited" is meaningless, and reserving against an unlimited partition can never
        // fail, so the absolute headroom would only mislead.
        var partition = Partition(capacity: null, headroomBytes: 512, headroomPercent: 2);

        ReservationService.HeadroomBytesFor(partition).Should().Be(0);
    }

    [Fact]
    public void HeadroomBytesFor_prefers_the_capacity_override()
    {
        var partition = Partition(capacity: 1_000_000, headroomBytes: 0, headroomPercent: 10);
        partition.CapacityOverrideBytes = 1000;

        ReservationService.HeadroomBytesFor(partition).Should().Be(100);
    }

    [Fact]
    public async Task TryReserveAsync_refuses_when_the_free_space_minus_headroom_cannot_take_it()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000, usedBytes: 500, headroomBytes: 200);

        // free = 1000 − 500 − 0 − 200 = 300.
        var ct = TestContext.Current.CancellationToken;
        (await harness.Reservations.TryReserveAsync(partition, 301, ReservationService.OwnerKindRequest, null, ct))
            .Should().BeNull();
        (await harness.Reservations.TryReserveAsync(partition, 300, ReservationService.OwnerKindRequest, null, ct))
            .Should().NotBeNull();
    }

    [Fact]
    public async Task TryReserveAsync_always_succeeds_on_a_partition_of_unknown_capacity()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", headroomBytes: 512L * 1024 * 1024);

        var reservation = await harness.Reservations.TryReserveAsync(
            partition, long.MaxValue / 2, ReservationService.OwnerKindRequest, null, TestContext.Current.CancellationToken);

        reservation.Should().NotBeNull();
    }

    [Fact]
    public async Task ReconcileAtStartupAsync_drops_every_stale_reservation_and_recomputes_reserved_bytes()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 10_000);
        var ct = TestContext.Current.CancellationToken;

        await harness.Reservations.TryReserveAsync(partition, 100, ReservationService.OwnerKindRequest, null, ct);
        await harness.Reservations.TryReserveAsync(partition, 200, ReservationService.OwnerKindUpload, "u_1", ct);
        await harness.Reservations.TryReserveAsync(partition, 300, ReservationService.OwnerKindJob, "j_1", ct);
        partition.ReservedBytes.Should().Be(600);

        // A counter left inconsistent by a crash between the two writes must be rebuilt, not adjusted.
        partition.ReservedBytes = 9_999;

        await harness.Reservations.ReconcileAtStartupAsync(ct);

        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task ReconcileAtStartupAsync_keeps_an_upload_reservation_whose_uploads_row_still_exists()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 10_000);
        var ct = TestContext.Current.CancellationToken;

        var upload = new UploadRow
        {
            Id = Id.New(Id.Upload),
            Kind = "rest",
            Path = "/x.bin",
            PartitionId = partition.Id,
            DeclaredSize = 200,
            PartSize = 200,
            HashState = [],
            ProviderSessionJson = "{}",
            ApiKeyId = "k_test",
            TempPath = ".psps-upload-x",
            CreatedAt = harness.Clock.UtcNow,
            LastActivityAt = harness.Clock.UtcNow,
            ExpiresAt = harness.Clock.UtcNow.AddHours(1),
        };
        await ((IUploadRepository)harness.Index).AddAsync(upload, ct);

        var live = await harness.Reservations.TryReserveAsync(partition, 200, ReservationService.OwnerKindUpload, upload.Id, ct);
        var orphan = await harness.Reservations.TryReserveAsync(partition, 100, ReservationService.OwnerKindUpload, "u_gone", ct);
        await harness.Reservations.TryReserveAsync(partition, 50, ReservationService.OwnerKindRequest, null, ct);
        partition.ReservedBytes.Should().Be(350);

        await harness.Reservations.ReconcileAtStartupAsync(ct);

        harness.Index.Reservations.Should().ContainSingle();
        harness.Index.Reservations.Should().ContainKey(live!.Id);
        harness.Index.Reservations.Should().NotContainKey(orphan!.Id);
        partition.ReservedBytes.Should().Be(200);
    }

    [Fact]
    public async Task ReconcileAtStartupAsync_keeps_a_job_reservation_whose_job_is_still_active()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 10_000);
        var ct = TestContext.Current.CancellationToken;

        var queued = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Migrate, new { }, [partition.Id], []), ct);
        var finished = await harness.Jobs.EnqueueAsync(new EnqueueJob(JobKinds.Migrate, new { }, [partition.Id], []), ct);
        finished.Status = JobStatus.Failed;
        await ((IJobRepository)harness.Index).UpdateAsync(finished, ct);

        var live = await harness.Reservations.TryReserveAsync(partition, 200, ReservationService.OwnerKindJob, queued.Id, ct);
        var orphan = await harness.Reservations.TryReserveAsync(partition, 100, ReservationService.OwnerKindJob, finished.Id, ct);
        var ownerless = await harness.Reservations.TryReserveAsync(partition, 50, ReservationService.OwnerKindJob, null, ct);
        partition.ReservedBytes.Should().Be(350);

        await harness.Reservations.ReconcileAtStartupAsync(ct);

        harness.Index.Reservations.Should().ContainSingle();
        harness.Index.Reservations.Should().ContainKey(live!.Id);
        harness.Index.Reservations.Should().NotContainKey(orphan!.Id);
        harness.Index.Reservations.Should().NotContainKey(ownerless!.Id);
        partition.ReservedBytes.Should().Be(200);
    }

    [Fact]
    public async Task ReconcileAtStartupAsync_recomputes_from_the_rows_that_survive()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 10_000);
        var ct = TestContext.Current.CancellationToken;

        // A reservation of an owner kind nothing reconciles (there is none today — this stands in for the
        // M3/M6 rows whose owner is still alive) proves the recompute is a rebuild, not a reset.
        await ((IReservationRepository)harness.Index).TryReserveAsync(
            new Reservation
            {
                Id = Id.New(Id.Reservation),
                PartitionId = partition.Id,
                Bytes = 250,
                OwnerKind = "keep",
                CreatedAt = harness.Clock.UtcNow,
            },
            0,
            ct);
        await harness.Reservations.TryReserveAsync(partition, 100, ReservationService.OwnerKindRequest, null, ct);
        partition.ReservedBytes = 0;

        await harness.Reservations.ReconcileAtStartupAsync(ct);

        harness.Index.Reservations.Should().ContainSingle();
        partition.ReservedBytes.Should().Be(250);
    }

    private static Partition Partition(long? capacity, long headroomBytes, double headroomPercent) => new()
    {
        Id = Id.New(Id.Partition),
        Name = "p",
        Provider = "fake",
        CapacityBytes = capacity,
        HeadroomBytes = headroomBytes,
        HeadroomPercent = headroomPercent,
    };
}

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Ids;

namespace Psps.Index.Tests;

public sealed class ReservationRepositoryTests(SqliteFixture fixture) : IClassFixture<SqliteFixture>
{
    private static Partition NewPartition(string id, string name, long? capacityBytes = null) =>
        new()
        {
            Id = id,
            Name = name,
            Provider = "localfs",
            CapacityBytes = capacityBytes,
            HeadroomBytes = 0,
            HeadroomPercent = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        };

    private static Reservation NewReservation(string partitionId, long bytes, string ownerKind = "request", string? ownerId = null) =>
        new()
        {
            Id = Id.New(Id.Reservation),
            PartitionId = partitionId,
            Bytes = bytes,
            OwnerKind = ownerKind,
            OwnerId = ownerId,
            CreatedAt = DateTimeOffset.UtcNow,
        };

    [Fact]
    public async Task TryReserveAsync_succeeds_exactly_on_the_capacity_boundary()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"boundary-ok-{id}", capacityBytes: 1000);
        partition.UsedBytes = 200;
        partition.ReservedBytes = 100;
        await partitions.AddAsync(partition, CancellationToken.None);

        // free = 1000 - 200 - 100 - headroom(50) = 650; reserving exactly 650 must succeed (>=, not >).
        var reservation = NewReservation(id, bytes: 650);
        var ok = await reservations.TryReserveAsync(reservation, headroomBytes: 50, CancellationToken.None);

        ok.Should().BeTrue();
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(750);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().Contain(r => r.Id == reservation.Id);
    }

    [Fact]
    public async Task TryReserveAsync_honours_a_capacity_shrink_even_under_a_user_override()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"shrink-reserve-{id}", capacityBytes: 10_000);
        partition.CapacityOverrideBytes = 8_000;
        await partitions.AddAsync(partition, CancellationToken.None);
        await partitions.AdjustUsedBytesAsync(id, 100, CancellationToken.None);

        // Without a shrink the override alone leaves 7900 free, so 500 fits easily.
        (await reservations.TryReserveAsync(NewReservation(id, 500), headroomBytes: 0, CancellationToken.None))
            .Should().BeTrue();

        // A quota failure records the shrink at used_bytes (100): the effective capacity is now
        // min(8000, 100), so there is nothing left to reserve even though the override says otherwise.
        await partitions.RecordHealthAsync(id, ok: false, "full", DateTimeOffset.UtcNow, shrinkCapacityToUsed: true, authFailure: false, CancellationToken.None);

        (await reservations.TryReserveAsync(NewReservation(id, 1), headroomBytes: 0, CancellationToken.None))
            .Should().BeFalse("the shrink caps the effective capacity under the user's override");
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes
            .Should().Be(500, "a refused reservation writes no row at all");

        // ...and the next successful health check lifts it.
        await partitions.ClearCapacityShrinkAsync(id, CancellationToken.None);
        (await reservations.TryReserveAsync(NewReservation(id, 1), headroomBytes: 0, CancellationToken.None))
            .Should().BeTrue();
    }

    [Fact]
    public async Task TryReserveAsync_treats_a_shrink_on_an_unknown_capacity_as_the_ceiling()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        // capacity_bytes null: the provider never reported one, so the partition is "unlimited"...
        await partitions.AddAsync(NewPartition(id, $"shrink-unknown-{id}"), CancellationToken.None);
        (await reservations.TryReserveAsync(NewReservation(id, 1_000_000), headroomBytes: 0, CancellationToken.None))
            .Should().BeTrue();

        // ...until a quota failure proves otherwise: the shrink alone is a real ceiling (used_bytes = 0).
        await partitions.RecordHealthAsync(id, ok: false, "full", DateTimeOffset.UtcNow, shrinkCapacityToUsed: true, authFailure: false, CancellationToken.None);

        (await reservations.TryReserveAsync(NewReservation(id, 1), headroomBytes: 0, CancellationToken.None))
            .Should().BeFalse("only 'nothing known at all' counts as unlimited");
    }

    [Fact]
    public async Task TryReserveAsync_fails_one_byte_past_the_capacity_boundary()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        var partition = NewPartition(id, $"boundary-fail-{id}", capacityBytes: 1000);
        partition.UsedBytes = 200;
        partition.ReservedBytes = 100;
        await partitions.AddAsync(partition, CancellationToken.None);

        // free = 650; reserving 651 must fail, and no reservation row / reserved_bytes bump happens.
        var reservation = NewReservation(id, bytes: 651);
        var ok = await reservations.TryReserveAsync(reservation, headroomBytes: 50, CancellationToken.None);

        ok.Should().BeFalse();
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(100);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().NotContain(r => r.Id == reservation.Id);
    }

    [Fact]
    public async Task TryReserveAsync_with_null_capacity_always_succeeds()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"unlimited-{id}", capacityBytes: null), CancellationToken.None);

        var reservation = NewReservation(id, bytes: long.MaxValue / 2);
        var ok = await reservations.TryReserveAsync(reservation, headroomBytes: 1_000_000, CancellationToken.None);

        ok.Should().BeTrue();
    }

    [Fact]
    public async Task TryReserveAsync_20_concurrent_calls_against_capacity_100_bytes_10_admits_exactly_10()
    {
        var id = Id.New(Id.Partition);
        using (var setupScope = fixture.CreateScope())
        {
            var partitions = setupScope.ServiceProvider.GetRequiredService<IPartitionRepository>();
            await partitions.AddAsync(NewPartition(id, $"race-{id}", capacityBytes: 100), CancellationToken.None);
        }

        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            // Separate scope per call => separate DbContext/connection, proving the conditional UPDATE
            // inside BEGIN IMMEDIATE is race-free rather than merely correct within one context.
            using var scope = fixture.CreateScope();
            var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();
            var reservation = NewReservation(id, bytes: 10);
            return await reservations.TryReserveAsync(reservation, headroomBytes: 0, CancellationToken.None);
        });

        var results = await Task.WhenAll(tasks);

        results.Count(ok => ok).Should().Be(10);

        using var assertScope = fixture.CreateScope();
        var finalPartitions = assertScope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        (await finalPartitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(100);
    }

    [Fact]
    public async Task ReleaseAsync_is_idempotent_and_never_drives_reserved_bytes_negative()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"release-{id}", capacityBytes: 1000), CancellationToken.None);

        var reservation = NewReservation(id, bytes: 40);
        (await reservations.TryReserveAsync(reservation, headroomBytes: 0, CancellationToken.None)).Should().BeTrue();

        await reservations.ReleaseAsync(reservation.Id, CancellationToken.None);
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(0);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().NotContain(r => r.Id == reservation.Id);

        // Idempotent: releasing again (unknown id now) is a no-op, not an error, and stays at zero.
        await reservations.ReleaseAsync(reservation.Id, CancellationToken.None);
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task DeleteWhereAsync_then_RecomputeReservedBytesAsync_restores_reserved_bytes_to_zero()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"reconcile-{id}", capacityBytes: 1000), CancellationToken.None);

        // "job" (not the shared fixture's default "request", which other tests in this class also write)
        // keeps DeleteWhereAsync's count scoped to just this test's rows.
        var r1 = NewReservation(id, bytes: 30, ownerKind: "job");
        var r2 = NewReservation(id, bytes: 20, ownerKind: "job");
        (await reservations.TryReserveAsync(r1, 0, CancellationToken.None)).Should().BeTrue();
        (await reservations.TryReserveAsync(r2, 0, CancellationToken.None)).Should().BeTrue();
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(50);

        var deleted = await reservations.DeleteWhereAsync("job", CancellationToken.None);
        deleted.Should().Be(2);

        // DeleteWhereAsync alone doesn't touch the cached counter (reconciliation runs recompute right after).
        (await reservations.GetAllAsync(CancellationToken.None)).Should().NotContain(r => r.Id == r1.Id || r.Id == r2.Id);

        await reservations.RecomputeReservedBytesAsync(CancellationToken.None);
        (await partitions.GetByIdAsync(id, CancellationToken.None))!.ReservedBytes.Should().Be(0);
    }

    [Fact]
    public async Task DeleteJobOrphansAsync_keeps_a_reservation_whose_job_is_queued_or_running()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();
        var jobs = scope.ServiceProvider.GetRequiredService<IJobRepository>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"job-orphans-{id}", capacityBytes: 1000), CancellationToken.None);

        var active = new Job
        {
            Id = Id.New(Id.Job),
            Kind = "migrate",
            Status = "running",
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var finished = new Job
        {
            Id = Id.New(Id.Job),
            Kind = "migrate",
            Status = "succeeded",
            ParamsJson = "{}",
            PartitionIdsJson = "[]",
            LockedPrefixesJson = "[]",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await jobs.AddAsync(active, CancellationToken.None);
        await jobs.AddAsync(finished, CancellationToken.None);

        var live = NewReservation(id, bytes: 10, ownerKind: "job", ownerId: active.Id);
        var orphan = NewReservation(id, bytes: 20, ownerKind: "job", ownerId: finished.Id);
        var ownerless = NewReservation(id, bytes: 30, ownerKind: "job");
        (await reservations.TryReserveAsync(live, 0, CancellationToken.None)).Should().BeTrue();
        (await reservations.TryReserveAsync(orphan, 0, CancellationToken.None)).Should().BeTrue();
        (await reservations.TryReserveAsync(ownerless, 0, CancellationToken.None)).Should().BeTrue();

        var deleted = await reservations.DeleteJobOrphansAsync(CancellationToken.None);

        deleted.Should().Be(2);
        var remaining = await reservations.GetAllAsync(CancellationToken.None);
        remaining.Should().Contain(r => r.Id == live.Id);
        remaining.Should().NotContain(r => r.Id == orphan.Id || r.Id == ownerless.Id);

        // The surviving row is deliberately left by the method under test, so this test takes it away again:
        // the fixture's database is shared with every other test in this class, and one of them counts the
        // "job" reservations it deletes.
        await reservations.ReleaseAsync(live.Id, CancellationToken.None);
    }

    [Fact]
    public async Task DeleteUploadOrphansAsync_keeps_a_reservation_whose_upload_row_exists_and_drops_the_orphan()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();
        var uploads = scope.ServiceProvider.GetRequiredService<IUploadRepository>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"orphans-{id}", capacityBytes: 1000), CancellationToken.None);

        var upload = new Upload
        {
            Id = Id.New(Id.Upload),
            Kind = "rest",
            Path = "/x.bin",
            PartitionId = id,
            DeclaredSize = 10,
            PartSize = 10,
            HashState = [],
            ProviderSessionJson = "{}",
            ApiKeyId = "k_test",
            TempPath = ".psps-upload-x",
            CreatedAt = DateTimeOffset.UtcNow,
            LastActivityAt = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
        };
        await uploads.AddAsync(upload, CancellationToken.None);

        var live = NewReservation(id, bytes: 10, ownerKind: "upload", ownerId: upload.Id);
        var orphan = NewReservation(id, bytes: 20, ownerKind: "upload", ownerId: Id.New(Id.Upload));
        (await reservations.TryReserveAsync(live, 0, CancellationToken.None)).Should().BeTrue();
        (await reservations.TryReserveAsync(orphan, 0, CancellationToken.None)).Should().BeTrue();

        var deleted = await reservations.DeleteUploadOrphansAsync(CancellationToken.None);

        deleted.Should().Be(1);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().Contain(r => r.Id == live.Id);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().NotContain(r => r.Id == orphan.Id);
    }

    [Fact]
    public async Task ReleaseAsync_inside_RunInTransactionAsync_commits_atomically_with_another_write()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"commit-{id}", capacityBytes: 1000), CancellationToken.None);

        var reservation = NewReservation(id, bytes: 40);
        (await reservations.TryReserveAsync(reservation, 0, CancellationToken.None)).Should().BeTrue();

        // Mirrors the upload-commit pattern (contracts.md): release the reservation in the same transaction
        // as `used_bytes += size`.
        await uow.RunInTransactionAsync(
            async ct =>
            {
                await reservations.ReleaseAsync(reservation.Id, ct);
                await partitions.AdjustUsedBytesAsync(id, 40, ct);
            },
            CancellationToken.None);

        var final = await partitions.GetByIdAsync(id, CancellationToken.None);
        final!.ReservedBytes.Should().Be(0);
        final.UsedBytes.Should().Be(40);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().NotContain(r => r.Id == reservation.Id);
    }

    [Fact]
    public async Task ReleaseAsync_inside_RunInTransactionAsync_rolls_back_with_the_other_write_on_throw()
    {
        using var scope = fixture.CreateScope();
        var partitions = scope.ServiceProvider.GetRequiredService<IPartitionRepository>();
        var reservations = scope.ServiceProvider.GetRequiredService<IReservationRepository>();
        var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

        var id = Id.New(Id.Partition);
        await partitions.AddAsync(NewPartition(id, $"rollback-{id}", capacityBytes: 1000), CancellationToken.None);

        var reservation = NewReservation(id, bytes: 40);
        (await reservations.TryReserveAsync(reservation, 0, CancellationToken.None)).Should().BeTrue();

        var act = () => uow.RunInTransactionAsync(
            async ct =>
            {
                await reservations.ReleaseAsync(reservation.Id, ct);
                await partitions.AdjustUsedBytesAsync(id, 40, ct);
                throw new InvalidOperationException("boom");
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();

        var final = await partitions.GetByIdAsync(id, CancellationToken.None);
        final!.ReservedBytes.Should().Be(40);
        final.UsedBytes.Should().Be(0);
        (await reservations.GetAllAsync(CancellationToken.None)).Should().Contain(r => r.Id == reservation.Id);
    }
}

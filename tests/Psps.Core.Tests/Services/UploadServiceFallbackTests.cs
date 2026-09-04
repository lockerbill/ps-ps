using FluentAssertions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Ids;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>FS §5.4 step 6 / DS §6.1 step 4: reserve, prepare, and fall back to the next candidate while —
/// and only while — the request body has not been touched yet.</summary>
public sealed class UploadServiceFallbackTests
{
    [Fact]
    public async Task PutAsync_releases_the_reservation_in_the_commit()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);

        await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(5, "the reserved bytes became used bytes in the same transaction");
    }

    [Fact]
    public async Task PutAsync_holds_the_reservation_while_the_body_is_streaming()
    {
        var harness = new ServiceTestHarness();
        var partition = harness.AddPartition("p1", capacityBytes: 1000);
        var adapter = harness.AdapterFor(partition);

        var duringPut = new List<(int Rows, long Reserved, long Used)>();
        adapter.ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "put", StringComparison.Ordinal))
            {
                duringPut.Add((harness.Index.Reservations.Count, partition.ReservedBytes, partition.UsedBytes));
            }

            return null;
        };

        await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        duringPut.Should().ContainSingle().Which.Should().Be((1, 5L, 0L));
    }

    [Fact]
    public async Task PutAsync_moves_to_the_next_candidate_when_the_reservation_loses_the_race()
    {
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var first = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        var second = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        // Something else claims p1's free space in the window between the placement decision and the reserve.
        harness.Index.BeforeTryReserve = r =>
        {
            if (string.Equals(r.PartitionId, first.Id, StringComparison.Ordinal))
            {
                first.UsedBytes = 1000;
            }
        };

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.PartitionId.Should().Be(second.Id);
        harness.AdapterFor(first).Calls.Should().BeEmpty("a candidate that could not be reserved is never even built");
        harness.Index.Reservations.Should().BeEmpty();
    }

    [Fact]
    public async Task PutAsync_falls_back_to_the_next_candidate_when_a_prepare_hits_quota()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        var adapter2 = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        // p1 has the most free space, so placement offers it first.
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.PartitionId.Should().Be(partition2.Id);
        adapter1.Calls.Should().NotContain(c => c.StartsWith("put ", StringComparison.Ordinal), "the body is never streamed to a partition whose prepare failed");
        partition1.HealthOk.Should().BeFalse();
        partition1.HealthError.Should().Be("account is full");
        partition1.CapacityShrunkBytes.Should().Be(partition1.UsedBytes, "a quota failure records a capacity shrink at what is already used");
        partition1.CapacityBytes.Should().Be(1000, "the shrink has its own column and never overwrites the provider's reading");
        partition1.ReservedBytes.Should().Be(0, "the failed candidate's reservation is released before the next one is tried");
        partition2.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();

        // M2.6.1 ruling: a quota failure must NOT request an on-demand health check — a check that then
        // succeeds would call RecordQuotaAsync and undo the capacity shrink just asserted above within
        // seconds, defeating the whole point of shrinking it. The shrink must hold until the next PERIODIC
        // check.
        harness.HealthTrigger.TryRead(out _).Should().BeFalse("a quota failure must not enqueue an on-demand health check");
    }

    [Fact]
    public async Task PutAsync_prepare_failure_leaves_another_request_s_reservation_alone()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2"));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);
        var ct = TestContext.Current.CancellationToken;

        // Another request is already streaming its body to p1 and holds 100 bytes there.
        var concurrent = new Reservation
        {
            Id = Id.New(Id.Reservation),
            PartitionId = partition1.Id,
            Bytes = 100,
            OwnerKind = ReservationService.OwnerKindRequest,
            CreatedAt = harness.Clock.UtcNow,
        };
        (await ((IReservationRepository)harness.Index).TryReserveAsync(concurrent, 0, ct)).Should().BeTrue();

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.PartitionId.Should().Be(partition2.Id);
        harness.Index.Reservations.Values.Should().ContainSingle().Which.Id.Should().Be(concurrent.Id);
        partition1.ReservedBytes.Should().Be(100, "recording a failed candidate must not roll back another request's reservation");
        partition1.CapacityShrunkBytes.Should().Be(partition1.UsedBytes);
    }

    [Fact]
    public async Task PutAsync_falls_back_and_marks_the_partition_unhealthy_when_a_prepare_hits_an_outage()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageUnavailableException("fake1", "provider is down") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2"));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.PartitionId.Should().Be(partition2.Id);
        partition1.HealthOk.Should().BeFalse();
        partition1.HealthError.Should().Be("provider is down");
        partition1.CapacityBytes.Should().Be(1000, "an outage says nothing about how much space the account has");
        partition1.CapacityShrunkBytes.Should().BeNull("and so records no capacity shrink either");
        harness.Index.Reservations.Should().BeEmpty();

        // M2.6.1 ruling: unlike a quota failure, an availability failure has no capacity shrink to protect,
        // so it still gets the fast on-demand check.
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue("an availability failure must still enqueue an on-demand health check");
        enqueued.Should().Be(partition1.Id);
    }

    [Fact]
    public async Task PutAsync_when_every_candidate_prepare_fails_throws_InsufficientStorage_listing_both()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        var adapter2 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageUnavailableException("fake2", "provider is down") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        var exception = await act.Should().ThrowAsync<InsufficientStorageException>();
        var rejected = ((System.Collections.IEnumerable)exception.Which.Details!["rejected"]!).Cast<object>().ToList();
        rejected.Should().HaveCount(2);
        rejected.Select(r => ((IReadOnlyDictionary<string, object?>)r)["reason"]!.ToString())
            .Should().Contain(r => r!.Contains("account is full", StringComparison.Ordinal))
            .And.Contain(r => r!.Contains("provider is down", StringComparison.Ordinal));
        harness.Index.Reservations.Should().BeEmpty();
    }

    [Fact]
    public async Task PutAsync_does_not_fall_back_when_the_quota_error_arrives_mid_body()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "put" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        var adapter2 = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        // The client stream cannot be rewound, so this is a 507 rather than a second attempt (FS §5.4 step 6).
        await act.Should().ThrowAsync<InsufficientStorageException>();
        adapter2.Calls.Should().BeEmpty("there is no fallback once the body is being consumed");
        adapter1.Calls.Should().Contain(
            c => c.StartsWith("stat vol/.psps-upload-", StringComparison.Ordinal),
            "the temp object is probed and removed on the way out");
        adapter1.Objects.Should().BeEmpty();
        partition1.CapacityShrunkBytes.Should().Be(partition1.UsedBytes);
        partition1.HealthOk.Should().BeFalse();
        partition1.ReservedBytes.Should().Be(0);
        partition2.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.HealthTrigger.TryRead(out _).Should().BeFalse("a quota failure must not enqueue an on-demand health check, mid-body or not");
    }

    [Fact]
    public async Task PutAsync_rethrows_and_releases_when_the_provider_goes_down_mid_body()
    {
        var adapter = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "put" ? new StorageUnavailableException("fake1", "provider is down") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        // Mapped to 503 ProviderError (retryable) by the HTTP layer — not remapped to InsufficientStorage.
        await act.Should().ThrowAsync<StorageUnavailableException>();
        partition.HealthOk.Should().BeFalse();
        partition.CapacityBytes.Should().Be(1000);
        partition.CapacityShrunkBytes.Should().BeNull();
        partition.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue("an availability failure must still enqueue an on-demand health check, mid-body or not");
        enqueued.Should().Be(partition.Id);
    }

    [Fact]
    public async Task PutAsync_quota_failure_on_an_overridden_partition_makes_the_next_choice_skip_it()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageQuotaExceededException("fake1", "account is full") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2"));

        // I1: the user's override is what every capacity consumer used to read, so a shrink written into
        // capacity_bytes was a silent no-op here. p1 has the most free space, so placement offers it first.
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 100, capacityOverrideBytes: 1000, usedBytes: 100);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);
        var ct = TestContext.Current.CancellationToken;

        var first = await harness.Placement.ChooseAsync(VirtualPath.Parse("/vol/file.txt"), 5, null, null, ct);
        first.Candidates[0].Id.Should().Be(partition1.Id, "the override puts p1 ahead before anything fails");

        var outcome = await TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        outcome.Node.Blob!.PartitionId.Should().Be(partition2.Id);
        partition1.CapacityShrunkBytes.Should().Be(100);
        partition1.CapacityOverrideBytes.Should().Be(1000, "the user's override is not the upload path's to rewrite");
        partition1.EffectiveCapacityBytes().Should().Be(100, "but the shrink caps it");

        var next = await harness.Placement.ChooseAsync(VirtualPath.Parse("/vol/other.txt"), 5, null, null, ct);

        next.Candidates.Should().NotContain(c => c.Id == partition1.Id);
        next.Result.Rejected.Should().Contain(r => r.Partition.Id == partition1.Id && r.Reason.StartsWith("free ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PutAsync_prepare_step_auth_failure_propagates_and_is_recorded_without_a_fallback()
    {
        var adapter1 = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "ensure-folder" ? new StorageAuthException("fake1", "bad credentials") : null,
        };
        var adapter2 = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter1), new FakeAdapterFactory("fake2", adapter2));
        var partition1 = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000, usedBytes: 100);
        harness.AddPartition("p2", provider: "fake2", capacityBytes: 1000, usedBytes: 500);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        // I3: credentials are not a capacity or availability problem, so FS §5.4 gives them no fallback.
        await act.Should().ThrowAsync<StorageAuthException>();
        adapter2.Calls.Should().BeEmpty("an auth failure is not a reason to try the next partition");
        partition1.HealthOk.Should().BeFalse();
        partition1.HealthError.Should().Be("bad credentials");
        partition1.AuthFailure.Should().BeTrue();
        partition1.CapacityShrunkBytes.Should().BeNull("an auth failure says nothing about how much space there is");
        partition1.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue("an auth failure still gets the fast on-demand check");
        enqueued.Should().Be(partition1.Id);
    }

    [Fact]
    public async Task PutAsync_auth_failure_mid_body_is_recorded_and_the_temp_object_removed()
    {
        var adapter = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "put" ? new StorageAuthException("fake1", "token expired") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        await act.Should().ThrowAsync<StorageAuthException>();
        partition.HealthOk.Should().BeFalse();
        partition.HealthError.Should().Be("token expired");
        partition.AuthFailure.Should().BeTrue();
        partition.CapacityShrunkBytes.Should().BeNull();
        partition.ReservedBytes.Should().Be(0);
        harness.Index.Reservations.Should().BeEmpty();
        adapter.Objects.Should().BeEmpty("the temp object is deleted on the way out");
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);
        harness.HealthTrigger.TryRead(out var enqueued).Should().BeTrue();
        enqueued.Should().Be(partition.Id);
    }

    [Fact]
    public async Task PutAsync_releases_the_reservation_when_the_index_commit_transaction_fails()
    {
        var adapter = new InMemoryAdapter();
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        // The commit is the first transaction after the move, so arming the hook as the move begins makes
        // exactly that transaction fail (EnsureFolderAsync's own transaction has already run by then).
        adapter.ThrowOn = (op, _) =>
        {
            if (string.Equals(op, "move", StringComparison.Ordinal))
            {
                harness.Index.ThrowOnNextTransaction = new InvalidOperationException("commit failed");
            }

            return null;
        };

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("commit failed");
        harness.Index.Reservations.Should().BeEmpty("the outer catch releases whatever the commit did not");
        partition.ReservedBytes.Should().Be(0);
        partition.UsedBytes.Should().Be(0, "a rolled-back commit adds nothing to used_bytes either");
        harness.Index.Nodes.Values.Should().NotContain(n => n.Kind == NodeKind.File);

        // Overwrite rule (DS §6.1): a brand-new file has no index row pointing at the moved object, so it is
        // a safe-to-delete orphan and the service cleans it up.
        adapter.Objects.Should().BeEmpty();
    }

    [Fact]
    public async Task PutAsync_releases_the_reservation_when_the_upload_fails_for_an_unrelated_reason()
    {
        var adapter = new InMemoryAdapter
        {
            ThrowOn = (op, _) => op == "move" ? new IOException("boom") : null,
        };
        var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var act = () => TestSupport.UploadAsync(harness, "/vol/file.txt", "hello"u8.ToArray());

        await act.Should().ThrowAsync<IOException>();
        harness.Index.Reservations.Should().BeEmpty();
        partition.ReservedBytes.Should().Be(0);
    }
}

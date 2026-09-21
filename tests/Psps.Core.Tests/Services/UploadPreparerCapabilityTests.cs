using FluentAssertions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Task 3's two placement guards, both enforced in <c>UploadPreparer.PrepareOneAsync</c> once the
/// candidate's adapter is in hand (FS §5.4 step 4a, §5.5; DS §5, §7.5):
///
/// <list type="bullet">
/// <item>a candidate whose adapter needs the upload's total length declared up front is skipped — recorded as
/// a rejection and the loop moves on — for any upload whose size is unknown, exactly like a partition the
/// free-space filter already removed;</item>
/// <item>a candidate whose adapter is case-insensitive refuses a name that collides with an existing sibling
/// only by case, before the parent folder is even touched.</item>
/// </list></summary>
public sealed class UploadPreparerCapabilityTests
{
    private static PrepareRequest Request(VirtualPath path, long? size, string? partitionOverride = null) =>
        new(path, size, partitionOverride, ReservationService.OwnerKindUpload, "u_test");

    // ------------------------------------------------------------ the declared-size filter

    [Fact]
    public async Task An_unknown_size_skips_a_partition_that_requires_a_declared_length()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var needsLength = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        harness.AdapterFor(needsLength).Capabilities |= AdapterCapabilities.RequiresUploadLength;
        var plain = harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var prepared = await harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/vol/file.bin"), size: null), TestContext.Current.CancellationToken);

        prepared.Partition.Id.Should().Be(plain.Id);
    }

    [Fact]
    public async Task A_known_size_is_never_filtered_even_when_the_first_candidate_requires_a_declared_length()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var needsLength = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        harness.AdapterFor(needsLength).Capabilities |= AdapterCapabilities.RequiresUploadLength;
        harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var prepared = await harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/vol/file.bin"), size: 10), TestContext.Current.CancellationToken);

        // Placement's own free-space ordering picks the candidate — the length filter never applies once the
        // size is known, so whichever the engine ordered first (the bigger one, p1) is the one prepared.
        prepared.Partition.Id.Should().Be(needsLength.Id);
    }

    [Fact]
    public async Task When_the_only_candidate_requires_a_declared_length_an_unknown_size_throws_InsufficientStorage()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"));
        var sole = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        harness.AdapterFor(sole).Capabilities |= AdapterCapabilities.RequiresUploadLength;

        var act = () => harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/vol/file.bin"), size: null), TestContext.Current.CancellationToken);

        var thrown = (await act.Should().ThrowAsync<InsufficientStorageException>()).Which;
        var rejected = (List<object?>)thrown.Details!["rejected"]!;
        rejected.Should().ContainSingle();
        var entry = (Dictionary<string, object?>)rejected[0]!;
        entry["partition"].Should().Be("p1");
        entry["reason"].Should().Be("provider requires a declared upload size");
    }

    [Fact]
    public async Task An_override_naming_a_length_requiring_partition_with_an_unknown_size_has_no_fallback()
    {
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1"), new FakeAdapterFactory("fake2"));
        var needsLength = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        harness.AdapterFor(needsLength).Capabilities |= AdapterCapabilities.RequiresUploadLength;
        harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var act = () => harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/vol/file.bin"), size: null, partitionOverride: "p1"),
            TestContext.Current.CancellationToken);

        var thrown = (await act.Should().ThrowAsync<InsufficientStorageException>()).Which;
        var rejected = (List<object?>)thrown.Details!["rejected"]!;
        rejected.Should().ContainSingle("an override has no fallback by construction");
        var entry = (Dictionary<string, object?>)rejected[0]!;
        entry["partition"].Should().Be("p1");
        entry["reason"].Should().Be("provider requires a declared upload size");
    }

    // ------------------------------------------------------------ the case-insensitive sibling guard

    [Fact]
    public async Task A_case_insensitive_adapter_refuses_a_name_that_differs_only_by_case_from_an_existing_sibling()
    {
        var adapter = new StubAdapter
        {
            Capabilities = AdapterCapabilities.None,
            StatResult = new ObjectInfo(ProviderPath.Parse("docs/Report.txt"), new ProviderRef("x"), false, 3, null, null, null, null, null),
        };
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var act = () => harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/docs/report.txt"), size: 3), TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ConflictException>();
        adapter.FolderTouched.Should().BeFalse("the reject happens before the parent folder is created");
    }

    [Fact]
    public async Task A_case_sensitive_adapter_lets_a_case_only_difference_through()
    {
        var adapter = new StubAdapter
        {
            Capabilities = AdapterCapabilities.CaseSensitive,
            StatResult = new ObjectInfo(ProviderPath.Parse("docs/Report.txt"), new ProviderRef("x"), false, 3, null, null, null, null, null),
        };
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var prepared = await harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/docs/report.txt"), size: 3), TestContext.Current.CancellationToken);

        prepared.Partition.Id.Should().Be(partition.Id);
        adapter.FolderTouched.Should().BeTrue();
    }

    [Fact]
    public async Task An_exact_case_match_is_an_ordinary_overwrite_not_a_conflict()
    {
        var adapter = new StubAdapter
        {
            Capabilities = AdapterCapabilities.None,
            StatResult = new ObjectInfo(ProviderPath.Parse("docs/report.txt"), new ProviderRef("x"), false, 3, null, null, null, null, null),
        };
        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", adapter));
        var partition = harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);

        var prepared = await harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/docs/report.txt"), size: 3), TestContext.Current.CancellationToken);

        prepared.Partition.Id.Should().Be(partition.Id);
        adapter.FolderTouched.Should().BeTrue();
    }

    [Fact]
    public async Task A_StorageException_from_the_guards_own_stat_is_a_prepare_failure_and_falls_back()
    {
        var failing = new StubAdapter
        {
            Capabilities = AdapterCapabilities.None,
            StatException = new StorageUnavailableException("fake1", "down"),
        };
        var ok = new InMemoryAdapter();

        using var harness = new ServiceTestHarness(new FakeAdapterFactory("fake1", failing), new FakeAdapterFactory("fake2", ok));
        harness.AddPartition("p1", provider: "fake1", capacityBytes: 1000);
        var partition2 = harness.AddPartition("p2", provider: "fake2", capacityBytes: 900);

        var prepared = await harness.Preparer.PrepareAsync(
            Request(VirtualPath.Parse("/docs/report.txt"), size: 3), TestContext.Current.CancellationToken);

        prepared.Partition.Id.Should().Be(partition2.Id, "an unavailable provider falls back like any other prepare failure, never a conflict");
    }

    /// <summary>Enough of <see cref="IStorageAdapter"/> for the case guard alone: a settable
    /// <see cref="Capabilities"/>, a canned (or throwing) <see cref="StatAsync"/>, and a flag proving whether
    /// <see cref="EnsureFolderAsync"/> was ever reached. Every other member is unreached by these tests.</summary>
    private sealed class StubAdapter : IStorageAdapter
    {
        public AdapterCapabilities Capabilities { get; set; }

        public ObjectInfo? StatResult { get; set; }

        public Exception? StatException { get; set; }

        public bool FolderTouched { get; private set; }

        public Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct) =>
            StatException is null ? Task.FromResult(StatResult) : throw StatException;

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct)
        {
            FolderTouched = true;
            return Task.CompletedTask;
        }

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct) => throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

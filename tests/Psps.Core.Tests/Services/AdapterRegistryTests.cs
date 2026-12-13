using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class AdapterRegistryTests
{
    private static readonly ProviderPath SomePath = ProviderPath.Parse("dir/file.bin");

    [Fact]
    public async Task GetAsync_caches_the_adapter_for_the_same_partition_and_UpdatedAt()
    {
        var factory = new FakeAdapterFactory();
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var first = await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        var second = await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        first.Should().BeSameAs(second);
        factory.CreateCalls.Should().ContainSingle();
    }

    [Fact]
    public async Task GetAsync_rebuilds_and_disposes_the_old_instance_when_UpdatedAt_changes()
    {
        var factory = new FakeAdapterFactory();
        var firstAdapter = (InMemoryAdapter)factory.Adapter;
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var first = await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        var secondAdapter = new InMemoryAdapter();
        factory.Adapter = secondAdapter;
        partition.UpdatedAt = partition.UpdatedAt.AddSeconds(1);

        var second = await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        second.Should().NotBeSameAs(first);
        Inner(second).Should().BeSameAs(secondAdapter);
        firstAdapter.Disposed.Should().BeTrue();
    }

    /// <summary>The registry hands out a lease-counted wrapper, so retiring an instance — because a config
    /// edit superseded it, or because it was invalidated — must not pull the real adapter out from under a
    /// call that is still running on it (M4 review I2). The instance is disposed once it is BOTH retired and
    /// idle, whichever comes last.</summary>
    [Fact]
    public async Task A_superseded_adapter_is_disposed_only_after_its_in_flight_call_finishes()
    {
        var held = new TrackingAdapter();
        var factory = new FakeAdapterFactory { Adapter = held };
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var first = await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        var inFlight = first.StatAsync(SomePath, CancellationToken.None);

        factory.Adapter = new TrackingAdapter();
        partition.UpdatedAt = partition.UpdatedAt.AddSeconds(1);
        await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        await registry.InvalidateAsync(partition.Id);

        held.Disposed.Should().BeFalse("a retired instance is still in use by the call that is running on it");

        held.Release();
        await inFlight;

        await PollUntilAsync(() => held.Disposed, "the retired adapter to be disposed once it went idle");
        held.Disposals.Should().Be(1, "the instance is torn down once, whoever released the last lease");
    }

    /// <summary>A download outlives the call that opened it: the lease belongs to the returned stream and is
    /// released when the caller disposes it, not when <c>OpenReadAsync</c> returns.</summary>
    [Fact]
    public async Task A_read_stream_holds_a_retired_adapter_open_until_the_stream_is_disposed()
    {
        var held = new TrackingAdapter();
        var factory = new FakeAdapterFactory { Adapter = held };
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var adapter = await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        var stream = await adapter.OpenReadAsync(new ProviderRef("{}"), null, TestContext.Current.CancellationToken);

        await registry.InvalidateAsync(partition.Id);
        held.Disposed.Should().BeFalse("the download is still reading from it");

        await stream.DisposeAsync();

        await PollUntilAsync(() => held.Disposed, "the retired adapter to be disposed once the stream closed");
        held.Disposals.Should().Be(1, "the instance is torn down once, whoever released the last lease");
    }

    /// <summary>Same for an upload session, which is held across many requests: the lease is released by the
    /// first of <c>CompleteAsync</c> / <c>AbortAsync</c> / <c>DisposeAsync</c>, and only once.</summary>
    [Fact]
    public async Task An_upload_session_holds_a_retired_adapter_open_until_it_is_finished()
    {
        var held = new TrackingAdapter();
        var factory = new FakeAdapterFactory { Adapter = held };
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var adapter = await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        var session = await adapter.BeginUploadAsync(SomePath, null, new PutOptions(), TestContext.Current.CancellationToken);

        await registry.InvalidateAsync(partition.Id);
        held.Disposed.Should().BeFalse("the upload session is still open on it");

        await session.AbortAsync(TestContext.Current.CancellationToken);
        await session.DisposeAsync();

        await PollUntilAsync(() => held.Disposed, "the retired adapter to be disposed once the session finished");
        held.Disposals.Should().Be(1, "the instance is torn down once, whoever released the last lease");
    }

    /// <summary>A session releases its lease exactly once even though the caller both aborts and disposes it
    /// — the shape Core actually uses (abort, then dispose in a <c>finally</c>). A second release would take
    /// the count negative, and the next operation's lease would then no longer be keeping the adapter
    /// alive.</summary>
    [Fact]
    public async Task A_finished_upload_session_releases_its_lease_exactly_once()
    {
        var held = new TrackingAdapter();
        var factory = new FakeAdapterFactory { Adapter = held };
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var adapter = await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        var session = await adapter.BeginUploadAsync(SomePath, null, new PutOptions(), TestContext.Current.CancellationToken);
        await session.AbortAsync(TestContext.Current.CancellationToken);
        await session.DisposeAsync();

        // The session is finished, so this call is now the only thing holding the adapter open.
        var inFlight = adapter.StatAsync(SomePath, CancellationToken.None);
        await registry.InvalidateAsync(partition.Id);

        held.Disposed.Should().BeFalse("the in-flight call holds the only lease — one released twice by the session would have cancelled it out");

        held.Release();
        await inFlight;

        await PollUntilAsync(() => held.Disposed, "the retired adapter to be disposed once the call finished");
        held.Disposals.Should().Be(1, "the instance is torn down once, whoever released the last lease");
    }

    [Fact]
    public async Task InvalidateAsync_disposes_and_removes_the_cached_instance()
    {
        var factory = new FakeAdapterFactory();
        var adapter = (InMemoryAdapter)factory.Adapter;
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();
        await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        await registry.InvalidateAsync(partition.Id);

        adapter.Disposed.Should().BeTrue();

        await registry.GetAsync(partition, TestContext.Current.CancellationToken);
        factory.CreateCalls.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetAsync_throws_Validation_for_an_unknown_provider_kind()
    {
        var registry = new AdapterRegistry([], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var act = () => registry.GetAsync(partition, TestContext.Current.CancellationToken);

        await act.Should().ThrowAsync<ValidationException>();
    }

    [Fact]
    public async Task GetAsync_decrypts_secret_fields_before_calling_the_factory()
    {
        var protector = new FakeSecretProtector();
        var factory = new FakeAdapterFactory();
        var registry = new AdapterRegistry([factory], protector, NullLogger<AdapterRegistry>.Instance);
        var protectedValue = protector.Protect("top-secret");
        var partition = MakePartition();
        partition.ConfigJson = $$"""{"path":"/mnt/x","secret":"{{protectedValue}}"}""";

        await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        var passedConfig = factory.CreateCalls.Single().Config;
        passedConfig["secret"]!.GetValue<string>().Should().Be("top-secret");
        passedConfig["path"]!.GetValue<string>().Should().Be("/mnt/x");
    }

    [Fact]
    public async Task GetAsync_evicts_a_failed_build_so_the_next_call_retries()
    {
        var factory = new FakeAdapterFactory();
        factory.ThrowQueue.Enqueue(new IOException("boom"));
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();

        var act = () => registry.GetAsync(partition, TestContext.Current.CancellationToken);
        await act.Should().ThrowAsync<IOException>();

        var second = await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        second.Should().NotBeNull();
        factory.CreateCalls.Should().HaveCount(2, "the failed first build must not be cached forever");
    }

    [Fact]
    public async Task GetAsync_does_not_poison_the_cache_when_the_first_callers_token_is_already_cancelled()
    {
        var factory = new FakeAdapterFactory();
        var registry = new AdapterRegistry([factory], new FakeSecretProtector(), NullLogger<AdapterRegistry>.Instance);
        var partition = MakePartition();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // The shared build is registry-owned (runs with CancellationToken.None internally), so a cancelled
        // caller's own token must never propagate into — or fault — the cached build for everyone else.
        var first = await registry.GetAsync(partition, cts.Token);
        var second = await registry.GetAsync(partition, TestContext.Current.CancellationToken);

        first.Should().BeSameAs(second);
        factory.CreateCalls.Should().ContainSingle();
        factory.CreateCallTokens.Should().ContainSingle();
        factory.CreateCallTokens[0].CanBeCanceled.Should().BeFalse("the shared build must use CancellationToken.None, never the first caller's own (already-cancelled) token");
    }

    private static Partition MakePartition() => new()
    {
        Id = "p_test",
        Name = "test",
        Provider = "fake",
        ConfigJson = """{"path":"/mnt/x"}""",
        CreatedAt = DateTimeOffset.UnixEpoch,
        UpdatedAt = DateTimeOffset.UnixEpoch,
    };

    /// <summary>What the registry actually built, behind the lease-counting wrapper it hands out.</summary>
    private static IStorageAdapter Inner(IStorageAdapter leased) => ((LeasedAdapter)leased).Inner;

    private static async Task PollUntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for {what}.");
    }

    /// <summary>An adapter whose <see cref="StatAsync"/> can be held open on demand, so a test can prove the
    /// registry keeps a retired instance alive while work is still running on it. Only the members those
    /// facts exercise do anything; the rest are never reached.</summary>
    private sealed class TrackingAdapter : IStorageAdapter
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private int _disposals;

        /// <summary>Read from the test thread while the registry disposes from wherever the last lease was
        /// released, so both are interlocked reads of one counter rather than a plain <c>bool</c>.</summary>
        public bool Disposed => Volatile.Read(ref _disposals) > 0;

        public int Disposals => Volatile.Read(ref _disposals);

        public AdapterCapabilities Capabilities => AdapterCapabilities.None;

        public void Release() => _gate.TrySetResult();

        public async Task<ObjectInfo?> StatAsync(ProviderPath path, CancellationToken ct)
        {
            await _gate.Task.ConfigureAwait(false);
            return null;
        }

        public Task<Stream> OpenReadAsync(ProviderRef @ref, ByteRange? range, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream([1, 2, 3]));

        public Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct) =>
            Task.FromResult<IUploadSession>(new TrackingSession());

        public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct) =>
            Task.FromResult<IUploadSession>(new TrackingSession());

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref _disposals);
            return ValueTask.CompletedTask;
        }

        public Task<HealthResult> CheckHealthAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<QuotaInfo> GetQuotaAsync(CancellationToken ct) => throw new NotSupportedException();

        public IAsyncEnumerable<ObjectInfo> ListAsync(ProviderPath prefix, bool recursive, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PutResult> PutAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task DeleteAsync(ProviderRef @ref, CancellationToken ct) => throw new NotSupportedException();

        public Task EnsureFolderAsync(ProviderPath folder, CancellationToken ct) => throw new NotSupportedException();

        public Task DeleteFolderIfEmptyAsync(ProviderPath folder, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A session that does nothing but exist, so a test can hold one open across a retirement.</summary>
    private sealed class TrackingSession : IUploadSession
    {
        public long BytesAccepted => 0;

        public int NextPartNumber => 1;

        public bool SupportsUnorderedParts => false;

        public Task AbortAsync(CancellationToken ct) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<PartResult> WritePartAsync(int partNumber, Stream content, long length, CancellationToken ct) =>
            throw new NotSupportedException();

        public string Serialize() => throw new NotSupportedException();
    }
}

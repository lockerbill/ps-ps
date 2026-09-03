using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

public sealed class AdapterRegistryTests
{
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
        second.Should().BeSameAs(secondAdapter);
        firstAdapter.Disposed.Should().BeTrue();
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
}

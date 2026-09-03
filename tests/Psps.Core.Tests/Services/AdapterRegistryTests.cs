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

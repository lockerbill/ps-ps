using Psps.Core.Abstractions.Storage;

namespace Psps.Core.Tests.Fakes;

/// <summary>Configurable <see cref="IStorageAdapterFactory"/> fake: a schema with one plain field ("path")
/// and one secret field ("secret"), returning a caller-supplied (or default) <see cref="InMemoryAdapter"/>.</summary>
public sealed class FakeAdapterFactory(string providerKind = "fake", IStorageAdapter? adapter = null) : IStorageAdapterFactory
{
    public string ProviderKind { get; } = providerKind;

    public IStorageAdapter Adapter { get; set; } = adapter ?? new InMemoryAdapter();

    public ConfigSchema ConfigSchema { get; set; } = new(
    [
        new ConfigField("path", "string", Required: true, Secret: false),
        new ConfigField("secret", "string", Required: false, Secret: true),
        new ConfigField("capacityBytes", "integer", Required: false, Secret: false),
    ]);

    /// <summary>Null (no OAuth) unless a test gives the factory a <see cref="FakeOAuthFlow"/> — which is what
    /// makes it an "OAuth provider" as far as <c>PartitionService</c> is concerned (DS §5).</summary>
    public IOAuthFlow? OAuth { get; set; }

    public List<PartitionConfig> CreateCalls { get; } = [];

    /// <summary>When non-empty, each <see cref="CreateAsync"/> call dequeues and throws one exception before
    /// falling back to returning <see cref="Adapter"/> once the queue is empty — for testing build-failure
    /// recovery (e.g. <c>AdapterRegistry</c> retrying after an evicted failed build).</summary>
    public Queue<Exception> ThrowQueue { get; } = new();

    /// <summary>Every <see cref="CancellationToken"/> received by <see cref="CreateAsync"/>, in call order —
    /// lets a test prove a caller's own token never reached the build (e.g. <c>AdapterRegistry</c> must
    /// always build with <see cref="CancellationToken.None"/>, regardless of what a racing caller passed in).</summary>
    public List<CancellationToken> CreateCallTokens { get; } = [];

    public Task<IStorageAdapter> CreateAsync(PartitionConfig config, CancellationToken ct)
    {
        CreateCalls.Add(config);
        CreateCallTokens.Add(ct);

        if (ThrowQueue.Count > 0)
        {
            throw ThrowQueue.Dequeue();
        }

        return Task.FromResult(Adapter);
    }
}

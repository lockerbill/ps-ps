using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Placement;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Wires up an <see cref="InMemoryIndex"/> + <see cref="AdapterRegistry"/> + every Task 4 service for
/// a test, with a helper to seed partitions backed by an <see cref="InMemoryAdapter"/>.</summary>
internal sealed class ServiceTestHarness
{
    public InMemoryIndex Index { get; } = new();

    public FakeClock Clock { get; } = new();

    public FakeSecretProtector Protector { get; } = new();

    public List<FakeAdapterFactory> Factories { get; }

    public AdapterRegistry Registry { get; }

    public NamespaceService Namespace { get; }

    public UploadService Upload { get; }

    public DownloadService Download { get; }

    public PartitionService Partitions { get; }

    public ApiKeyService ApiKeys { get; }

    public PlacementService Placement { get; }

    public ReservationService Reservations { get; }

    public RuleStore Rules { get; }

    public HealthState HealthState { get; } = new();

    public HealthCheckTrigger HealthTrigger { get; } = new();

    public HealthService Health { get; }

    public FakePspsSettings Settings { get; } = new();

    public ServiceTestHarness(params FakeAdapterFactory[] factories)
    {
        Factories = [.. (factories.Length > 0 ? factories : [new FakeAdapterFactory()])];
        Registry = new AdapterRegistry(Factories, Protector, NullLogger<AdapterRegistry>.Instance);
        Namespace = new NamespaceService(Index, Index, Index, Registry, Index, Clock, NullLogger<NamespaceService>.Instance);
        Rules = new RuleStore(Index, Index, new RuleCache());
        Placement = new PlacementService(Index, Rules, new PlacementEngine());
        Reservations = new ReservationService(Index, Index, Settings, Clock, NullLogger<ReservationService>.Instance);
        Upload = new UploadService(Index, Index, Index, Registry, Index, Clock, Namespace, Placement, Reservations, HealthTrigger, NullLogger<UploadService>.Instance);
        Download = new DownloadService(Index, Index, Index, Registry, Clock, NullLogger<DownloadService>.Instance);
        Partitions = new PartitionService(Index, Index, Index, Registry, Protector, Index, Settings, Clock, HealthState);
        ApiKeys = new ApiKeyService(Index, Clock);
        Health = new HealthService(Index, Registry, Clock, HealthState, NullLogger<HealthService>.Instance);
    }

    /// <summary>Seeds a partition directly into the index (bypassing <see cref="PartitionService.AddAsync"/>),
    /// backed by <paramref name="adapter"/> (a fresh <see cref="InMemoryAdapter"/> if omitted).</summary>
    public Partition AddPartition(
        string name,
        InMemoryAdapter? adapter = null,
        PartitionState state = PartitionState.Active,
        long? capacityBytes = null,
        long? capacityOverrideBytes = null,
        long? capacityShrunkBytes = null,
        long usedBytes = 0,
        long reservedBytes = 0,
        long headroomBytes = 0,
        double headroomPercent = 0,
        string provider = "fake")
    {
        var factory = Factories.FirstOrDefault(f => f.ProviderKind == provider)
            ?? throw new InvalidOperationException($"No factory registered for provider '{provider}'.");

        if (adapter is not null)
        {
            factory.Adapter = adapter;
        }

        var partition = new Partition
        {
            Id = Id.New(Id.Partition),
            Name = name,
            Provider = provider,
            Root = "ps-ps",
            State = state,
            CapacityBytes = capacityBytes,
            CapacityOverrideBytes = capacityOverrideBytes,
            CapacityShrunkBytes = capacityShrunkBytes,
            UsedBytes = usedBytes,
            ReservedBytes = reservedBytes,
            HeadroomBytes = headroomBytes,
            HeadroomPercent = headroomPercent,
            ConfigJson = """{"path":"/mnt/x"}""",
            CreatedAt = Clock.UtcNow,
            UpdatedAt = Clock.UtcNow,
        };

        ((IPartitionRepository)Index).AddAsync(partition, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return partition;
    }

    public InMemoryAdapter AdapterFor(Partition partition) =>
        (InMemoryAdapter)Factories.First(f => f.ProviderKind == partition.Provider).Adapter;
}

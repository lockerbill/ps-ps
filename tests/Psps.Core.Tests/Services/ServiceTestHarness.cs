using Microsoft.Extensions.Logging.Abstractions;
using Psps.Core.Abstractions.Index;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Ids;
using Psps.Core.Jobs;
using Psps.Core.Jobs.Handlers;
using Psps.Core.Paths;
using Psps.Core.Placement;
using Psps.Core.Security;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Wires up an <see cref="InMemoryIndex"/> + <see cref="AdapterRegistry"/> + every Task 4 service for
/// a test, with a helper to seed partitions backed by an <see cref="InMemoryAdapter"/>.</summary>
internal sealed class ServiceTestHarness : IDisposable
{
    public InMemoryIndex Index { get; } = new();

    public FakeClock Clock { get; } = new();

    public FakeSecretProtector Protector { get; } = new();

    /// <summary>What Core reported through <see cref="Psps.Core.Abstractions.IPspsMetrics"/> (DS §13): the
    /// registry's metered adapters, and the upload services' transfer bytes.</summary>
    public RecordingPspsMetrics Metrics { get; } = new();

    public List<FakeAdapterFactory> Factories { get; }

    public AdapterRegistry Registry { get; }

    public NamespaceService Namespace { get; }

    public UploadService Upload { get; }

    public DownloadService Download { get; }

    public PartitionService Partitions { get; }

    /// <summary>What <see cref="Partitions"/> logged. Most services get a <c>NullLogger</c> here; this one
    /// is captured because a diagnostic the OAuth exchange is REQUIRED to emit is only provable by reading
    /// it back — as is the requirement that it carries no code, secret or token.</summary>
    public CapturingLogger<PartitionService> PartitionLog { get; } = new();

    public ApiKeyService ApiKeys { get; }

    /// <summary>The M9 share links (DS §8.5).</summary>
    public ShareService Shares { get; }

    /// <summary>The per-share password lockout <see cref="Shares"/> consults and feeds. In the server this is
    /// a singleton; here it is per-harness, so one test's failed attempts never lock another's.</summary>
    public ShareLockout Lockout { get; }

    /// <summary>Argon2id costs 64 MiB and three passes per check; a Core test asserting share behaviour is not
    /// paying that, so it hashes to a string the test can read instead.</summary>
    public FakePasswordHasher PasswordHasher { get; } = new();

    public PlacementService Placement { get; }

    public ReservationService Reservations { get; }

    public RuleStore Rules { get; }

    public HealthState HealthState { get; } = new();

    public HealthCheckTrigger HealthTrigger { get; } = new();

    public HealthService Health { get; }

    /// <summary>The pending OAuth flows <see cref="Partitions"/> hands states out of (DS §7.3).</summary>
    public OAuthStateStore OAuthStates { get; }

    public FakePspsSettings Settings { get; } = new();

    /// <summary>Scratch <c>dataDir</c> for the part buffer; only ever created on disk when a test actually
    /// buffers something. Removed by <see cref="Dispose"/>.</summary>
    public string DataDir { get; } = Path.Combine(Path.GetTempPath(), "psps-tests", Ulid.NewString());

    public UploadPreparer Preparer { get; }

    public UploadCommitter Committer { get; }

    /// <summary>The reuse DECISION the committer asks (<c>dedup.mode</c> gate). Defaults to
    /// <see cref="NoDedupPolicy"/> so a test only sees dedup when it opts in with
    /// <see cref="EnableDedup"/> or its own stand-in; the committer sees this property through a forwarding
    /// shim, so it can be replaced after construction. Reference REMOVAL always goes to the real
    /// <see cref="Blobs"/>.</summary>
    public IDedupPolicy Dedup { get; set; } = NoDedupPolicy.Instance;

    /// <summary>The real <see cref="BlobService"/>: what <see cref="Namespace"/> and <see cref="Committer"/>
    /// use for reference removal, and what <see cref="EnableDedup"/> points <see cref="Dedup"/> at.</summary>
    public BlobService Blobs { get; }

    /// <summary>The M6 trash: what every delete and every overwrite goes through.</summary>
    public TrashService Trash { get; }

    public PartBufferService PartBuffer { get; }

    public UploadLocks Locks { get; } = new();

    /// <summary>The per-blob holder-decision lock <see cref="Blobs"/> and <see cref="Trash"/> share; a
    /// singleton in the server.</summary>
    public BlobLocks BlobLocks { get; } = new();

    public UploadSessionService Sessions { get; }

    /// <summary>The M6 job table service every write path consults for path locks.</summary>
    public JobService Jobs { get; }

    /// <summary>The waits the M8 bandwidth governor ASKED for, instead of sleeping them: the arithmetic
    /// behind <c>jobs.maxBytesPerSecond</c> is assertable without any test taking a second (FS §18).</summary>
    public List<TimeSpan> GovernorDelays { get; } = [];

    public TransferGovernor Governor { get; }

    /// <summary>The M8 cross-partition mover (DS §8.6). Its log is captured because the one thing a failed
    /// source delete is REQUIRED to do is warn — and to name ids only, never a user path.</summary>
    public BlobMigrator Migrator { get; }

    public CapturingLogger<BlobMigrator> MigratorLog { get; } = new();

    /// <summary>What the <c>rebalance</c> job logged: a skipped move is REQUIRED to say why, and that is only
    /// provable by reading it back.</summary>
    public CapturingLogger<RebalanceJob> RebalanceLog { get; } = new();

    /// <summary>What the <c>scrub</c> job logged: a partition it skipped and a row it could not locate are
    /// both REQUIRED to say so.</summary>
    public CapturingLogger<ScrubJob> ScrubLog { get; } = new();

    public MigrationService Migrations { get; }

    /// <summary>The M8 rebalance planner's service half (FS §9): what <c>POST /v1/rebalance/plan</c> and
    /// <c>/apply</c> sit on.</summary>
    public RebalanceService Rebalance { get; }

    /// <summary>The M8 scrub's judgement half (FS §8.2): what <c>POST /v1/integrity/scrub</c> enqueues and
    /// what the <c>scrub</c> job calls per blob.</summary>
    public IntegrityService Integrity { get; }

    /// <summary>What <see cref="Integrity"/> logged: a non-ok verdict is REQUIRED to warn, naming ids and a
    /// partition name but never a user path.</summary>
    public CapturingLogger<IntegrityService> IntegrityLog { get; } = new();

    /// <summary>The M8 index snapshot (FS §11): the service behind <c>POST /v1/index/snapshot</c> and the
    /// scheduled <c>index-snapshot</c> job, over a <see cref="FakeIndexExporter"/> rather than a real
    /// <c>VACUUM INTO</c> (which <c>Psps.Index.Tests</c> covers).</summary>
    public FakeIndexExporter Exporter { get; } = new();

    public IndexSnapshotService IndexSnapshots { get; }

    /// <summary>What <see cref="IndexSnapshots"/> logged: a partition that refused its copy of the index is
    /// REQUIRED to warn, naming the partition and nothing of its config.</summary>
    public CapturingLogger<IndexSnapshotService> IndexSnapshotLog { get; } = new();

    /// <summary>The M8 rescan (FS §4.4, §11): what <c>POST /v1/partitions/{id}/rescan</c> and the initial
    /// rescan on add put to work.</summary>
    public RescanService Rescan { get; }

    /// <summary>What <see cref="Rescan"/> logged: every object it could not account for, and every
    /// <c>used_bytes</c> correction, are REQUIRED to say so — and to name ids and partition names only.</summary>
    public CapturingLogger<RescanService> RescanLog { get; } = new();

    public JobSignal Signal { get; } = new();

    /// <summary>The handlers <see cref="Dispatcher"/> resolves, by kind. A test adds a
    /// <see cref="FakeJobHandler"/> here before enqueueing work of that kind.</summary>
    public List<IJobHandler> Handlers { get; } = [];

    /// <summary>The job whose handler is "running" on this harness, if any. The dispatcher stamps it through
    /// <c>FakeJobScope.SetCurrentJob</c>; a test can set it directly to stand in for a handler.</summary>
    public CurrentJob CurrentJob { get; } = new();

    public JobDispatcher Dispatcher { get; }

    public ServiceTestHarness(params FakeAdapterFactory[] factories)
    {
        Factories = [.. (factories.Length > 0 ? factories : [new FakeAdapterFactory()])];
        OAuthStates = new OAuthStateStore(Clock);
        Registry = new AdapterRegistry(Factories, Protector, NullLogger<AdapterRegistry>.Instance, secrets: null, metrics: Metrics);
        Jobs = new JobService(Index, Clock, Signal, CurrentJob);
        Blobs = new BlobService(Index, Index, Index, Registry, Index, Clock, Jobs, BlobLocks, NullLogger<BlobService>.Instance);
        Dispatcher = new JobDispatcher(
            () => new FakeJobScope(this), Index, JobKinds.Singletons, Settings, Clock, NullLogger<JobDispatcher>.Instance);
        Trash = new TrashService(
            Index, Index, Index, Registry, Index, Clock, Blobs, Jobs, Settings, NullLogger<TrashService>.Instance);
        Namespace = new NamespaceService(
            Index, Index, Index, Registry, Index, Clock, Blobs, new ForwardingDedupPolicy(this), Trash, Jobs, Settings,
            NullLogger<NamespaceService>.Instance);
        Rules = new RuleStore(Index, Index, new RuleCache());
        Placement = new PlacementService(Index, Rules, new PlacementEngine());
        Reservations = new ReservationService(Index, Index, Settings, Clock, NullLogger<ReservationService>.Instance);
        Preparer = new UploadPreparer(Index, Registry, Placement, Reservations, HealthTrigger, Clock, NullLogger<UploadPreparer>.Instance);
        Committer = new UploadCommitter(
            Index, Index, Index, Index, Clock, Namespace, Reservations, Preparer,
            new ForwardingDedupPolicy(this), Trash, Settings, NullLogger<UploadCommitter>.Instance);
        PartBuffer = new PartBufferService(DataDir, Settings, Index);
        Sessions = new UploadSessionService(
            Index, Index, Index, Registry, Index, Index, Clock, Namespace, Preparer, Committer,
            PartBuffer, Locks, Jobs, Settings, NullLogger<UploadSessionService>.Instance, Metrics);
        Upload = new UploadService(Index, Namespace, Preparer, Committer, Jobs, NullLogger<UploadService>.Instance, Metrics);
        Download = new DownloadService(Index, Index, Index, Registry, Clock, NullLogger<DownloadService>.Instance);
        ApiKeys = new ApiKeyService(Index, Clock);
        Lockout = new ShareLockout(Clock);
        Shares = new ShareService(
            Index, Index, Index, Index, PasswordHasher, Lockout, Clock, NullLogger<ShareService>.Instance);
        Health = new HealthService(Index, Registry, Clock, HealthState, NullLogger<HealthService>.Instance);
        Partitions = new PartitionService(
            Index, Index, Index, Registry, Protector, Index, Settings, Clock, HealthState, Index, Sessions, OAuthStates, Health,
            Jobs, PartitionLog);

        // The M6 folder handlers are part of the harness rather than something each test wires up: they are
        // what NamespaceService's move/copy/delete now enqueue, so a test that calls those and drives the
        // dispatcher should get the real work done without knowing the handler types exist.
        Handlers.Add(new FolderDeleteJob(Namespace, Index, Index, NullLogger<FolderDeleteJob>.Instance));
        Handlers.Add(new FolderMoveJob(Namespace, Index, Index, Index, Registry, Index, NullLogger<FolderMoveJob>.Instance));
        Handlers.Add(new FolderCopyJob(Namespace, Index, Index, Index, NullLogger<FolderCopyJob>.Instance));

        // M8: the migrator and the one-blob `migrate` job, wired the same way the server does (DS §8.6).
        Governor = new TransferGovernor(Settings, Clock, (wait, _) =>
        {
            GovernorDelays.Add(wait);
            return Task.CompletedTask;
        });
        Migrator = new BlobMigrator(
            Index, Index, Index, Registry, Reservations, Jobs, Governor, Index, BlobLocks, Settings, Clock, MigratorLog);
        Migrations = new MigrationService(Index, Index, Index, Jobs);
        Handlers.Add(new MigrateJob(Index, Index, Migrator, NullLogger<MigrateJob>.Instance));
        Handlers.Add(new DrainJob(Index, Index, Index, Placement, Migrator, Index, NullLogger<DrainJob>.Instance));
        Rebalance = new RebalanceService(Index, Index, Index, Rules, Index, Jobs, Index, Clock);
        Handlers.Add(new RebalanceJob(Index, Index, Index, Migrator, Index, RebalanceLog));
        Integrity = new IntegrityService(Index, Index, Index, Jobs, Index, Clock, IntegrityLog);
        Handlers.Add(new ScrubJob(Index, Index, Index, Registry, Integrity, Index, ScrubLog));
        IndexSnapshots = new IndexSnapshotService(
            Exporter, Index, Registry, Index, Jobs, Settings, Clock, DataDir, IndexSnapshotLog);
        Handlers.Add(new IndexSnapshotJob(IndexSnapshots));
        Rescan = new RescanService(
            Index, Index, Index, Index, Registry, Namespace, Jobs, Index, Settings, Clock, RescanLog);
        Handlers.Add(new RescanJob(Rescan));
    }

    /// <summary>Runs the dispatcher until it has nothing queued or running left, and returns the job row as it
    /// now stands. One <c>RunOnceAsync</c> starts what it can; <c>DrainAsync</c> waits for those to finish;
    /// the loop repeats because a job may only have become startable once another released its
    /// partitions.</summary>
    public async Task<Job> RunJobToCompletionAsync(string jobId, CancellationToken ct)
    {
        for (var pass = 0; pass < 50; pass++)
        {
            await Dispatcher.RunOnceAsync(ct);
            await Dispatcher.DrainAsync();

            var job = await ((IJobRepository)Index).GetByIdAsync(jobId, ct);
            if (job is null || JobStatus.IsTerminal(job.Status))
            {
                return job ?? throw new InvalidOperationException($"job '{jobId}' vanished");
            }
        }

        throw new InvalidOperationException($"job '{jobId}' never reached a terminal state");
    }

    /// <summary>Turns on real reference-mode dedup: the setting the namespace and committer read, plus the
    /// real <see cref="BlobService"/> behind the committer's reuse lookup — i.e. what
    /// <c>DedupPolicySelector</c> wires up in the server.</summary>
    public void EnableDedup()
    {
        Settings.Current.Dedup.Mode = DedupPolicySelector.ReferenceMode;
        Dedup = Blobs;
    }

    /// <summary>Turns dedup off for a test that wants the pre-dedup behaviour (a copy that really copies).
    /// The default <see cref="PspsOptions"/> mode is <c>reference</c>, so this is an explicit opt-out.</summary>
    public void DisableDedup()
    {
        Settings.Current.Dedup.Mode = "off";
        Dedup = NoDedupPolicy.Instance;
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
        string provider = "fake",
        IReadOnlyList<string>? tags = null)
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
            Tags = [.. tags ?? []],
            ConfigJson = """{"path":"/mnt/x"}""",
            CreatedAt = Clock.UtcNow,
            UpdatedAt = Clock.UtcNow,
        };

        ((IPartitionRepository)Index).AddAsync(partition, TestContext.Current.CancellationToken).GetAwaiter().GetResult();
        return partition;
    }

    /// <summary>A SECOND <see cref="UploadSessionService"/> over the same index and adapters, with its own
    /// locks, preparer and committer — i.e. what a different process (or the same one after a restart) sees.
    /// Everything it needs must come from the <c>uploads</c> row.</summary>
    public UploadSessionService NewSessionService()
    {
        var preparer = new UploadPreparer(Index, Registry, Placement, Reservations, HealthTrigger, Clock, NullLogger<UploadPreparer>.Instance);
        var committer = new UploadCommitter(
            Index, Index, Index, Index, Clock, Namespace, Reservations, preparer,
            new ForwardingDedupPolicy(this), Trash, Settings, NullLogger<UploadCommitter>.Instance);

        return new UploadSessionService(
            Index, Index, Index, Registry, Index, Index, Clock, Namespace, preparer, committer,
            new PartBufferService(DataDir, Settings, Index), new UploadLocks(), Jobs, Settings,
            NullLogger<UploadSessionService>.Instance, Metrics);
    }

    public InMemoryAdapter AdapterFor(Partition partition) =>
        (InMemoryAdapter)Factories.First(f => f.ProviderKind == partition.Provider).Adapter;

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(DataDir))
            {
                Directory.Delete(DataDir, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>An <see cref="IJobScope"/> over the harness itself: the same in-memory index and the
    /// handlers a test put in <see cref="Handlers"/>. Nothing to dispose — a real scope owns a DbContext, this
    /// one owns nothing.</summary>
    private sealed class FakeJobScope(ServiceTestHarness harness) : IJobScope
    {
        public IJobRepository Jobs => harness.Index;

        public IJobHandler? Resolve(string kind) =>
            harness.Handlers.FirstOrDefault(h => string.Equals(h.Kind, kind, StringComparison.Ordinal));

        public void SetCurrentJob(Job job) => harness.CurrentJob.Job = job;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Lets <see cref="Dedup"/> be swapped after the committer has already been built.</summary>
    private sealed class ForwardingDedupPolicy(ServiceTestHarness harness) : IDedupPolicy
    {
        public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
            harness.Dedup.FindReusableAsync(sha256, size, ct);

        public Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct) =>
            harness.Dedup.AddReferenceAsync(blob, path, meta, ct);
    }
}

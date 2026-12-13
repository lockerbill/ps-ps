using System.Runtime.CompilerServices;
using System.Text;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Fakes;

/// <summary>In-memory fake of all six repository interfaces plus <see cref="IUnitOfWork"/>, for Core service
/// unit tests. No real transactions: <c>RunInTransactionAsync</c> just runs the work (so, unlike real SQLite,
/// writes already applied before a mid-transaction throw are NOT rolled back — callers must still get their
/// write ORDER right). Several interfaces share method signatures (e.g. every
/// <c>*Repository.GetByIdAsync(string, CancellationToken)</c> differs only by return type, and
/// <c>ISettingsRepository</c>/<c>ISchemaMetaRepository</c> are identical shapes over different tables), so
/// every member is implemented explicitly to keep each interface's storage separate.
///
/// Enforces the two real, non-deferrable RESTRICT foreign keys (<c>nodes.blob_id -&gt; blobs.id</c> and
/// <c>blobs.holder_node_id -&gt; nodes.id</c>) plus <c>blobs.partition_id -&gt; partitions.id</c>, throwing
/// <see cref="InvalidOperationException"/> on violation, so a caller that gets the write order wrong fails
/// the same way it would against real SQLite with <c>PRAGMA foreign_keys=ON</c>.</summary>
public sealed partial class InMemoryIndex :
    INodeRepository, IBlobRepository, IPartitionRepository, IApiKeyRepository, ISettingsRepository, ISchemaMetaRepository,
    IReservationRepository, IPlacementRuleRepository, IJobRepository, IUploadRepository, IRebalancePlanRepository,
    IIndexSnapshotRepository, IUnitOfWork
{
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Blob> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Partition> _partitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Used, long Reserved)> _partitionCounters = new(StringComparer.Ordinal);

    /// <summary>The columns the health and upload paths own, kept beside the stored partition for the same
    /// reason as <see cref="_partitionCounters"/>: <see cref="IPartitionRepository.UpdateAsync"/> restores
    /// them over a caller's stale copy, mirroring the real repository's <c>IsModified = false</c> list.</summary>
    private readonly Dictionary<string, PartitionOwnedColumns> _partitionOwnedColumns = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ApiKey> _apiKeys = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _settings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _schemaMeta = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, Node> Nodes => _nodes;

    public IReadOnlyDictionary<string, Blob> Blobs => _blobs;

    public IReadOnlyDictionary<string, Partition> Partitions => _partitions;

    /// <summary>Number of <see cref="IBlobRepository.GetByIdsAsync"/> calls, for tests asserting batched
    /// (not per-item) blob resolution.</summary>
    public int BlobGetByIdsCallCount { get; private set; }

    /// <summary>Number of <see cref="IPartitionRepository.GetAllAsync"/> calls, for tests asserting batched
    /// (not per-item) partition resolution.</summary>
    public int PartitionGetAllCallCount { get; private set; }

    /// <summary>Called with a blob id just before ANY write to that blob row — the whole-row
    /// <see cref="IBlobRepository.UpdateAsync"/> and the conditional
    /// <see cref="IBlobRepository.TryStampVerdictAsync"/> alike. It is the seam for the one race a verdict
    /// writer has to survive: an overwrite or a migration committing between the read a verdict was decided
    /// from and the write that records it (see <see cref="RepointBlob"/>).</summary>
    public Action<string>? BeforeBlobWrite { get; set; }

    /// <summary>Re-points a stored blob at a DIFFERENT row identity — a new partition, holder or provider
    /// ref — the way a committed overwrite or migration does, without firing
    /// <see cref="BeforeBlobWrite"/>. The row is replaced by a copy, so a caller still holding the old
    /// instance holds a snapshot of the blob as it was, which is exactly the stale write a verdict must not
    /// perform.</summary>
    public void RepointBlob(string blobId, string? partitionId = null, string? holderNodeId = null, string? providerRef = null)
    {
        var copy = CopyOf(_blobs[blobId]);
        copy.PartitionId = partitionId ?? copy.PartitionId;
        copy.ProviderRef = providerRef ?? copy.ProviderRef;
        copy.HolderNodeId = holderNodeId ?? copy.HolderNodeId;
        _blobs[blobId] = copy;
    }

    /// <summary>Off by default: the fake hands out its own stored <see cref="Node"/> and <see cref="Blob"/>
    /// instances, so one caller's in-memory change is every other caller's too. On, the reads two concurrent
    /// operations decide from — node by id, by path and by blob, trashed node by id, blob by id — return
    /// COPIES, the way two requests with their own index contexts each hold their own rows; only a write
    /// makes a change visible to the other. That is what a race between two such operations needs: with
    /// shared instances, the second one would see the first one's uncommitted edits.</summary>
    public bool SnapshotReads { get; set; }

    private Node? Snapshot(Node? node) => node is null || !SnapshotReads ? node : CopyOf(node);

    private Blob? Snapshot(Blob? blob) => blob is null || !SnapshotReads ? blob : CopyOf(blob);

    private static Node CopyOf(Node node) => new()
    {
        Id = node.Id,
        ParentId = node.ParentId,
        Name = node.Name,
        Kind = node.Kind,
        Path = node.Path,
        State = node.State,
        Size = node.Size,
        ContentType = node.ContentType,
        Mtime = node.Mtime,
        CreatedAt = node.CreatedAt,
        UpdatedAt = node.UpdatedAt,
        BlobId = node.BlobId,
        IsCanonical = node.IsCanonical,
        UserMetaJson = node.UserMetaJson,
        TrashedAt = node.TrashedAt,
        TrashOriginalPath = node.TrashOriginalPath,
        TrashReason = node.TrashReason,
        TrashProviderRef = node.TrashProviderRef,
    };

    private static Blob CopyOf(Blob stored) => new()
    {
        Id = stored.Id,
        Sha256 = stored.Sha256,
        Md5 = stored.Md5,
        Size = stored.Size,
        ETag = stored.ETag,
        ProviderHashKind = stored.ProviderHashKind,
        ProviderHash = stored.ProviderHash,
        PartitionId = stored.PartitionId,
        ProviderRef = stored.ProviderRef,
        HolderNodeId = stored.HolderNodeId,
        RefCount = stored.RefCount,
        CreatedAt = stored.CreatedAt,
        LastVerifiedAt = stored.LastVerifiedAt,
        VerifyStatus = stored.VerifyStatus,
        VerifyDetail = stored.VerifyDetail,
    };

    // ---------------------------------------------------------------- INodeRepository

    Task<Node?> INodeRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(Snapshot(_nodes.GetValueOrDefault(id)));

    Task<IReadOnlyList<Node>> INodeRepository.GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ids);
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<Node> result = [.. _nodes.Values.Where(n => wanted.Contains(n.Id))];
        return Task.FromResult(result);
    }

    Task<Node?> INodeRepository.GetLiveByPathAsync(VirtualPath path, CancellationToken ct) =>
        Task.FromResult(Snapshot(LiveNodeAt(path.Value)));

    Task<IReadOnlyList<Node>> INodeRepository.GetLiveByPathsAsync(IReadOnlyCollection<VirtualPath> paths, CancellationToken ct)
    {
        var wanted = paths.Select(p => p.Value).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<Node> result = [.. _nodes.Values.Where(n => n.State == NodeState.Live && wanted.Contains(n.Path))];
        return Task.FromResult(result);
    }

    Task<Page<Node>> INodeRepository.ListChildrenAsync(string? parentId, string? cursor, int limit, CancellationToken ct)
    {
        var ordered = _nodes.Values
            .Where(n => n.State == NodeState.Live && n.ParentId == parentId)
            .OrderBy(n => n.Name, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult(Paginate(ordered, n => n.Name, cursor, limit));
    }

    Task<Page<Node>> INodeRepository.ListSubtreeAsync(VirtualPath root, string? cursor, int limit, CancellationToken ct)
    {
        var ordered = LiveDescendantsOf(root).OrderBy(n => n.Path, StringComparer.Ordinal).ToList();
        return Task.FromResult(Paginate(ordered, n => n.Path, cursor, limit));
    }

    Task<int> INodeRepository.CountLiveFilesUnderAsync(VirtualPath root, CancellationToken ct) =>
        Task.FromResult(LiveDescendantsOf(root).Count(n => n.Kind == NodeKind.File));

    Task<long> INodeRepository.SumLiveFileBytesUnderAsync(VirtualPath root, CancellationToken ct) =>
        Task.FromResult(LiveDescendantsOf(root).Where(n => n.Kind == NodeKind.File).Sum(n => n.Size));

    Task<bool> INodeRepository.HasLiveChildrenAsync(string nodeId, CancellationToken ct) =>
        Task.FromResult(_nodes.Values.Any(n => n.State == NodeState.Live && n.ParentId == nodeId));

    Task<IReadOnlyList<Node>> INodeRepository.ListLiveByBlobAsync(string blobId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Node>>(
            [.. _nodes.Values
                .Where(n => n.State == NodeState.Live && string.Equals(n.BlobId, blobId, StringComparison.Ordinal))
                .OrderBy(n => n.Path, StringComparer.Ordinal)
                .Select(n => Snapshot(n)!)]);

    Task<IReadOnlyList<Node>> INodeRepository.ListByBlobAsync(string blobId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<Node>>(
            [.. _nodes.Values
                .Where(n => string.Equals(n.BlobId, blobId, StringComparison.Ordinal))
                .OrderBy(n => n.Path, StringComparer.Ordinal)
                .Select(n => Snapshot(n)!)]);

    Task INodeRepository.AddAsync(Node node, CancellationToken ct)
    {
        // The unique index on `path` is filtered to state = live (DS §3.2), so a TRASHED node may share a
        // path with a live one — which is exactly what an overwrite leaves behind, and what a rescan's
        // import-conflict creates.
        if (node.State == NodeState.Live && LiveNodeAt(node.Path) is not null)
        {
            throw new AlreadyExistsException($"'{node.Path}' already exists.");
        }

        CheckNodeBlobFk(node);
        CheckNodeParentFk(node);
        _nodes[node.Id] = node;
        return Task.CompletedTask;
    }

    Task INodeRepository.UpdateAsync(Node node, CancellationToken ct)
    {
        CheckNodeBlobFk(node);
        CheckNodeParentFk(node);
        _nodes[node.Id] = node;
        return Task.CompletedTask;
    }

    Task INodeRepository.DeleteAsync(string id, CancellationToken ct)
    {
        if (_blobs.Values.Any(b => string.Equals(b.HolderNodeId, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"FK violation: node '{id}' is still a blob holder (blobs.holder_node_id -> nodes.id).");
        }

        if (_nodes.Values.Any(n => string.Equals(n.ParentId, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"FK violation: node '{id}' still has children (nodes.parent_id -> nodes.id).");
        }

        _nodes.Remove(id);
        CascadeSharesOf(id);
        return Task.CompletedTask;
    }

    Task INodeRepository.RewriteSubtreePathsAsync(VirtualPath oldRoot, VirtualPath newRoot, CancellationToken ct)
    {
        var oldPrefix = oldRoot.Value;
        var newPrefix = newRoot.Value;

        foreach (var node in _nodes.Values.Where(n => n.State == NodeState.Live))
        {
            if (string.Equals(node.Path, oldPrefix, StringComparison.Ordinal))
            {
                node.Path = newPrefix;
            }
            else if (node.Path.StartsWith(oldPrefix + "/", StringComparison.Ordinal))
            {
                node.Path = newPrefix + node.Path[oldPrefix.Length..];
            }
        }

        return Task.CompletedTask;
    }

    Task<IReadOnlyList<string>> INodeRepository.ListPartitionIdsUnderAsync(VirtualPath root, CancellationToken ct)
    {
        var ids = LiveDescendantsOf(root)
            .Where(n => n.Kind == NodeKind.File && n.BlobId is not null)
            .Select(n => _blobs.GetValueOrDefault(n.BlobId!)?.PartitionId)
            .Where(id => id is not null)
            .Select(id => id!)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return Task.FromResult<IReadOnlyList<string>>(ids);
    }

    async IAsyncEnumerable<Node> INodeRepository.StreamLiveFilesUnderAsync(VirtualPath root, string? afterPath, [EnumeratorCancellation] CancellationToken ct)
    {
        var items = LiveDescendantsOf(root)
            .Where(n => n.Kind == NodeKind.File)
            .Where(n => afterPath is null || string.CompareOrdinal(n.Path, afterPath) > 0)
            .OrderBy(n => n.Path, StringComparer.Ordinal)
            .ToList();
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return item;
        }
    }

    // ---------------------------------------------------------------- IBlobRepository

    Task<Blob?> IBlobRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(Snapshot(_blobs.GetValueOrDefault(id)));

    Task IBlobRepository.AddAsync(Blob blob, CancellationToken ct)
    {
        CheckBlobHolderFk(blob);
        CheckBlobPartitionFk(blob);
        _blobs[blob.Id] = blob;
        return Task.CompletedTask;
    }

    /// <summary>Mirrors the real repository's <c>IsModified = false</c> on <c>ref_count</c>: the stored
    /// count survives an entity write, so <see cref="IBlobRepository.AdjustRefCountAsync"/> stays its only
    /// writer.</summary>
    Task IBlobRepository.UpdateAsync(Blob blob, CancellationToken ct)
    {
        BeforeBlobWrite?.Invoke(blob.Id);
        CheckBlobHolderFk(blob);

        if (_blobs.TryGetValue(blob.Id, out var stored) && !ReferenceEquals(stored, blob))
        {
            blob.RefCount = stored.RefCount;
        }

        _blobs[blob.Id] = blob;
        return Task.CompletedTask;
    }

    Task IBlobRepository.AdjustRefCountAsync(string id, int delta, CancellationToken ct)
    {
        if (_blobs.TryGetValue(id, out var blob))
        {
            blob.RefCount += delta;
        }

        return Task.CompletedTask;
    }

    Task IBlobRepository.DeleteAsync(string id, CancellationToken ct)
    {
        if (_nodes.Values.Any(n => string.Equals(n.BlobId, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"FK violation: blob '{id}' is still referenced by a node (nodes.blob_id -> blobs.id).");
        }

        _blobs.Remove(id);
        return Task.CompletedTask;
    }

    Task<Blob?> IBlobRepository.FindLiveAsync(string sha256, long size, CancellationToken ct)
    {
        var match = _blobs.Values.OrderBy(b => b.Id, StringComparer.Ordinal).FirstOrDefault(b =>
            string.Equals(b.Sha256, sha256, StringComparison.OrdinalIgnoreCase) &&
            b.Size == size &&
            _nodes.TryGetValue(b.HolderNodeId, out var holder) &&
            holder.State == NodeState.Live &&
            holder.IsCanonical &&
            _partitions.TryGetValue(b.PartitionId, out var p) &&
            p.State is PartitionState.Active or PartitionState.ReadOnly);

        return Task.FromResult(match);
    }

    Task<IReadOnlyList<Blob>> IBlobRepository.GetByIdsAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        BlobGetByIdsCallCount++;
        var wanted = ids.ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<Blob> result = [.. _blobs.Values.Where(b => wanted.Contains(b.Id))];
        return Task.FromResult(result);
    }

    async IAsyncEnumerable<Blob> IBlobRepository.StreamByPartitionAsync(string partitionId, [EnumeratorCancellation] CancellationToken ct)
    {
        var items = _blobs.Values
            .Where(b => string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal))
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .ToList();

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return item;
        }
    }

    // ---------------------------------------------------------------- IPartitionRepository

    Task<IReadOnlyList<Partition>> IPartitionRepository.GetAllAsync(CancellationToken ct)
    {
        PartitionGetAllCallCount++;
        return Task.FromResult<IReadOnlyList<Partition>>([.. _partitions.Values]);
    }

    Task<Partition?> IPartitionRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(_partitions.GetValueOrDefault(id));

    Task<Partition?> IPartitionRepository.GetByNameAsync(string name, CancellationToken ct) =>
        Task.FromResult(_partitions.Values.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.Ordinal)));

    Task<Partition?> IPartitionRepository.GetByIdOrNameAsync(string idOrName, CancellationToken ct) =>
        Task.FromResult(_partitions.GetValueOrDefault(idOrName)
            ?? _partitions.Values.FirstOrDefault(p => string.Equals(p.Name, idOrName, StringComparison.Ordinal)));

    Task IPartitionRepository.AddAsync(Partition p, CancellationToken ct)
    {
        _partitions[p.Id] = p;
        SyncPartitionCounters(p);
        SyncPartitionOwnedColumns(p);
        return Task.CompletedTask;
    }

    /// <summary>Mirrors the real repository: the live counters and every column the health/upload paths own
    /// keep the values the store holds, so a caller writing back a stale copy can never roll back a
    /// concurrent reservation, commit, health check or capacity shrink. They come from
    /// <see cref="_partitionCounters"/>/<see cref="_partitionOwnedColumns"/> rather than from the stored
    /// object, because unit tests usually hand back the very instance the store already holds.</summary>
    Task IPartitionRepository.UpdateAsync(Partition p, CancellationToken ct)
    {
        if (_partitionCounters.TryGetValue(p.Id, out var counters))
        {
            p.UsedBytes = counters.Used;
            p.ReservedBytes = counters.Reserved;
        }

        if (_partitionOwnedColumns.TryGetValue(p.Id, out var owned))
        {
            owned.ApplyTo(p);
        }

        _partitions[p.Id] = p;
        return Task.CompletedTask;
    }

    Task IPartitionRepository.RecordHealthAsync(
        string id,
        bool ok,
        string? error,
        DateTimeOffset checkedAt,
        bool shrinkCapacityToUsed,
        bool authFailure,
        CancellationToken ct)
    {
        if (_partitions.TryGetValue(id, out var partition))
        {
            partition.HealthOk = ok;
            partition.HealthError = error;
            partition.HealthCheckedAt = checkedAt;
            partition.AuthFailure = authFailure;
            // Deliberately NOT partition.UpdatedAt: a health check is not a configuration change, and
            // touching it would re-key the adapter registry's cache on every scheduled sweep (mirrors the
            // real repository).

            if (shrinkCapacityToUsed)
            {
                // Own column, never capacity_bytes — the real repository's shrink caps the EFFECTIVE
                // capacity and leaves both the provider's reading and the user's override alone.
                partition.CapacityShrunkBytes = partition.UsedBytes;
            }

            SyncPartitionOwnedColumns(partition);
        }

        return Task.CompletedTask;
    }

    /// <summary>Mirrors the real repository: never touches <c>UpdatedAt</c> (a breaker flip is not a
    /// configuration change), and never writes <see cref="Partition.UsedBytes"/>/<see cref="Partition.ReservedBytes"/>
    /// — this only ever sets <see cref="Partition.State"/> and <see cref="Partition.PreviousState"/>.</summary>
    Task IPartitionRepository.SetStateAsync(string id, PartitionState state, string? previousState, CancellationToken ct)
    {
        if (_partitions.TryGetValue(id, out var partition))
        {
            partition.State = state;
            partition.PreviousState = previousState;
        }

        return Task.CompletedTask;
    }

    Task IPartitionRepository.DeleteAsync(string id, CancellationToken ct)
    {
        if (_blobs.Values.Any(b => string.Equals(b.PartitionId, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"FK violation: partition '{id}' still has blobs referencing it (blobs.partition_id -> partitions.id).");
        }

        if (_reservations.Values.Any(r => string.Equals(r.PartitionId, id, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"FK violation: partition '{id}' still has reservations referencing it (reservations.partition_id -> partitions.id).");
        }

        // index_snapshots.partition_id is the one partition FK that CASCADES (a snapshot row records a
        // backup, not user data), so the fake takes those rows with the partition rather than refusing.
        RemoveSnapshotsOfPartition(id);

        _partitions.Remove(id);
        _partitionCounters.Remove(id);
        _partitionOwnedColumns.Remove(id);
        return Task.CompletedTask;
    }

    Task IPartitionRepository.AdjustUsedBytesAsync(string id, long delta, CancellationToken ct)
    {
        if (_partitions.TryGetValue(id, out var partition))
        {
            partition.UsedBytes += delta;
            SyncPartitionCounters(partition);
        }

        return Task.CompletedTask;
    }

    /// <summary>Records the authoritative counter values after any write that legitimately changes them, so
    /// <see cref="IPartitionRepository.UpdateAsync"/> can restore them over a caller's stale copy.</summary>
    private void SyncPartitionCounters(Partition p) => _partitionCounters[p.Id] = (p.UsedBytes, p.ReservedBytes);

    /// <inheritdoc cref="SyncPartitionCounters"/>
    private void SyncPartitionOwnedColumns(Partition p) => _partitionOwnedColumns[p.Id] = PartitionOwnedColumns.From(p);

    Task IPartitionRepository.RecordQuotaAsync(string id, long? capacityBytes, long? providerUsedBytes, CancellationToken ct)
    {
        if (_partitions.TryGetValue(id, out var partition))
        {
            partition.CapacityBytes = capacityBytes;
            partition.ProviderUsedBytes = providerUsedBytes;
            SyncPartitionOwnedColumns(partition);
        }

        return Task.CompletedTask;
    }

    Task IPartitionRepository.ClearCapacityShrinkAsync(string id, CancellationToken ct)
    {
        if (_partitions.TryGetValue(id, out var partition))
        {
            partition.CapacityShrunkBytes = null;
            SyncPartitionOwnedColumns(partition);
        }

        return Task.CompletedTask;
    }

    /// <summary>Mirrors <c>PartitionRepository.UpdateConfigFieldAsync</c>: one config field, only while the
    /// stored <see cref="Partition.UpdatedAt"/> equals <paramref name="expectedUpdatedAt"/> at millisecond
    /// precision (<c>false</c> otherwise), never <see cref="Partition.UpdatedAt"/> itself, and a missing row is
    /// a <see cref="NotFoundException"/>.</summary>
    Task<bool> IPartitionRepository.UpdateConfigFieldAsync(
        string partitionId,
        string field,
        string encryptedValue,
        DateTimeOffset expectedUpdatedAt,
        CancellationToken ct)
    {
        if (!ConfigFieldName.IsPlainIdentifier(field))
        {
            throw new ArgumentException("A config field name must be a plain identifier.", nameof(field));
        }

        if (!_partitions.TryGetValue(partitionId, out var partition))
        {
            throw new NotFoundException($"Partition '{partitionId}' not found.");
        }

        if (partition.UpdatedAt.ToUnixTimeMilliseconds() != expectedUpdatedAt.ToUnixTimeMilliseconds())
        {
            return Task.FromResult(false);
        }

        var config = System.Text.Json.Nodes.JsonNode.Parse(partition.ConfigJson) as System.Text.Json.Nodes.JsonObject ?? [];
        config[field] = encryptedValue;
        partition.ConfigJson = config.ToJsonString();
        SyncPartitionOwnedColumns(partition);
        return Task.FromResult(true);
    }

    /// <summary>Mirrors <c>PartitionRepository.ReplaceConfigAsync</c>: config and <c>UpdatedAt</c>, nothing
    /// else, and a missing row is a <see cref="NotFoundException"/>.</summary>
    Task IPartitionRepository.ReplaceConfigAsync(string partitionId, string configJson, DateTimeOffset updatedAt, CancellationToken ct)
    {
        if (!_partitions.TryGetValue(partitionId, out var partition))
        {
            throw new NotFoundException($"Partition '{partitionId}' not found.");
        }

        partition.ConfigJson = configJson;
        partition.UpdatedAt = updatedAt;
        SyncPartitionOwnedColumns(partition);
        return Task.CompletedTask;
    }

    /// <summary>The health/upload-owned half of a partition row, plus the config the write-back and reauth
    /// own — everything <c>PartitionRepository.UpdateAsync</c> marks <c>IsModified = false</c> beyond the two
    /// counters.</summary>
    private readonly record struct PartitionOwnedColumns(
        string ConfigJson,
        long? CapacityBytes,
        long? ProviderUsedBytes,
        long? CapacityShrunkBytes,
        bool HealthOk,
        string? HealthError,
        DateTimeOffset? HealthCheckedAt,
        bool AuthFailure)
    {
        public static PartitionOwnedColumns From(Partition p) => new(
            p.ConfigJson,
            p.CapacityBytes,
            p.ProviderUsedBytes,
            p.CapacityShrunkBytes,
            p.HealthOk,
            p.HealthError,
            p.HealthCheckedAt,
            p.AuthFailure);

        public void ApplyTo(Partition p)
        {
            p.ConfigJson = ConfigJson;
            p.CapacityBytes = CapacityBytes;
            p.ProviderUsedBytes = ProviderUsedBytes;
            p.CapacityShrunkBytes = CapacityShrunkBytes;
            p.HealthOk = HealthOk;
            p.HealthError = HealthError;
            p.HealthCheckedAt = HealthCheckedAt;
            p.AuthFailure = AuthFailure;
        }
    }

    Task<int> IPartitionRepository.CountBlobsAsync(string partitionId, CancellationToken ct) =>
        Task.FromResult(_blobs.Values.Count(b => string.Equals(b.PartitionId, partitionId, StringComparison.Ordinal)));

    // ---------------------------------------------------------------- IApiKeyRepository

    Task<ApiKey?> IApiKeyRepository.GetByPrefixAsync(string prefix, CancellationToken ct) =>
        Task.FromResult(_apiKeys.Values.FirstOrDefault(k => string.Equals(k.Prefix, prefix, StringComparison.Ordinal)));

    Task<ApiKey?> IApiKeyRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(_apiKeys.GetValueOrDefault(id));

    Task<IReadOnlyList<ApiKey>> IApiKeyRepository.GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ApiKey>>([.. _apiKeys.Values]);

    Task IApiKeyRepository.AddAsync(ApiKey key, CancellationToken ct)
    {
        _apiKeys[key.Id] = key;
        return Task.CompletedTask;
    }

    Task IApiKeyRepository.UpdateAsync(ApiKey key, CancellationToken ct)
    {
        _apiKeys[key.Id] = key;
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- ISettingsRepository

    Task<string?> ISettingsRepository.GetAsync(string key, CancellationToken ct) =>
        Task.FromResult(_settings.GetValueOrDefault(key));

    Task ISettingsRepository.SetAsync(string key, string valueJson, CancellationToken ct)
    {
        _settings[key] = valueJson;
        return Task.CompletedTask;
    }

    Task ISettingsRepository.DeleteAsync(string key, CancellationToken ct)
    {
        _settings.Remove(key);
        return Task.CompletedTask;
    }

    Task<IReadOnlyDictionary<string, string>> ISettingsRepository.GetAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_settings, StringComparer.Ordinal));

    // ---------------------------------------------------------------- ISchemaMetaRepository

    Task<string?> ISchemaMetaRepository.GetAsync(string key, CancellationToken ct) =>
        Task.FromResult(_schemaMeta.GetValueOrDefault(key));

    Task ISchemaMetaRepository.SetAsync(string key, string value, CancellationToken ct)
    {
        _schemaMeta[key] = value;
        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- IUnitOfWork

    /// <summary>How many times <see cref="IUnitOfWork.ResetTracking"/> has been called. The fake tracks
    /// nothing, so there is nothing to clear — but a long-running handler is supposed to call it at every
    /// checkpoint, and this is what lets a test say so.</summary>
    public int ResetTrackingCalls { get; private set; }

    public void ResetTracking() => ResetTrackingCalls++;

    public Task<T> RunInTransactionAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        if (BeforeTransaction is { } hook)
        {
            return RunAfterHookAsync(hook, () => RunInTransactionNowAsync(work, ct), ct);
        }

        return RunInTransactionNowAsync(work, ct);
    }

    public Task RunInTransactionAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        if (BeforeTransaction is { } hook)
        {
            return RunAfterHookAsync(
                hook,
                async () =>
                {
                    await RunInTransactionNowAsync(work, ct);
                    return true;
                },
                ct);
        }

        return RunInTransactionNowAsync(work, ct);
    }

    /// <summary>Awaited at the start of every <c>RunInTransactionAsync</c>, before its work runs: the seam a
    /// test parks one operation on, between the reads it decided from and the commit that acts on them, so
    /// that another operation can run in the gap deterministically. A test that runs several operations
    /// tells them apart with an <see cref="AsyncLocal{T}"/> of its own.</summary>
    public Func<CancellationToken, Task>? BeforeTransaction { get; set; }

    private static async Task<T> RunAfterHookAsync<T>(Func<CancellationToken, Task> hook, Func<Task<T>> run, CancellationToken ct)
    {
        await hook(ct);
        return await run();
    }

    private Task<T> RunInTransactionNowAsync<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var injected = TakeInjectedTransactionFailure();
        return injected is not null ? Task.FromException<T>(injected) : work(ct);
    }

    private Task RunInTransactionNowAsync(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        var injected = TakeInjectedTransactionFailure();
        return injected is not null ? Task.FromException(injected) : work(ct);
    }

    /// <summary>Set to make the very next <c>RunInTransactionAsync</c> call fail with this exception instead
    /// of running its work (the hook clears itself, so only one transaction fails). Lets a test drive a
    /// service's compensation/rollback path into failing.</summary>
    public Exception? ThrowOnNextTransaction { get; set; }

    /// <summary>How many <c>RunInTransactionAsync</c> calls to let through before
    /// <see cref="ThrowOnNextTransaction"/> fires. Lets a test aim the failure at a specific transaction
    /// (e.g. an upload's commit rather than the <c>EnsureFolderAsync</c> that precedes it).</summary>
    public int TransactionsToSkipBeforeThrow { get; set; }

    private Exception? TakeInjectedTransactionFailure()
    {
        if (ThrowOnNextTransaction is null)
        {
            return null;
        }

        if (TransactionsToSkipBeforeThrow > 0)
        {
            TransactionsToSkipBeforeThrow--;
            return null;
        }

        var injected = ThrowOnNextTransaction;
        ThrowOnNextTransaction = null;
        return injected;
    }

    // ---------------------------------------------------------------- helpers

    private void CheckNodeBlobFk(Node node)
    {
        if (node.BlobId is not null && !_blobs.ContainsKey(node.BlobId))
        {
            throw new InvalidOperationException($"FK violation: node '{node.Id}' references missing blob '{node.BlobId}' (nodes.blob_id -> blobs.id).");
        }
    }

    private void CheckNodeParentFk(Node node)
    {
        if (node.ParentId is not null && !_nodes.ContainsKey(node.ParentId))
        {
            throw new InvalidOperationException($"FK violation: node '{node.Id}' references missing parent '{node.ParentId}' (nodes.parent_id -> nodes.id).");
        }
    }

    private void CheckBlobPartitionFk(Blob blob)
    {
        if (!_partitions.ContainsKey(blob.PartitionId))
        {
            throw new InvalidOperationException($"FK violation: blob '{blob.Id}' references missing partition '{blob.PartitionId}' (blobs.partition_id -> partitions.id).");
        }
    }

    private void CheckBlobHolderFk(Blob blob)
    {
        if (!_nodes.ContainsKey(blob.HolderNodeId))
        {
            throw new InvalidOperationException($"FK violation: blob '{blob.Id}' references missing holder node '{blob.HolderNodeId}' (blobs.holder_node_id -> nodes.id).");
        }
    }

    private Node? LiveNodeAt(string path) =>
        _nodes.Values.FirstOrDefault(n => n.State == NodeState.Live && string.Equals(n.Path, path, StringComparison.Ordinal));

    private IEnumerable<Node> LiveDescendantsOf(VirtualPath root)
    {
        if (root.IsRoot)
        {
            return _nodes.Values.Where(n => n.State == NodeState.Live);
        }

        var prefix = root.Value + "/";
        return _nodes.Values.Where(n => n.State == NodeState.Live && n.Path.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary><paramref name="ordered"/> already sorted by <paramref name="keySelector"/> — ascending by
    /// default (children by name, blobs by id); <paramref name="descending"/> true for a table listed newest
    /// first by id (shares). Either way the cursor names the last key the previous page returned, and this
    /// resumes strictly beyond it in that same order — the one pagination walk every fake repository's
    /// <c>ListAsync</c> shares, so a table that lists in reverse does not need its own copy of the loop.</summary>
    private static Page<T> Paginate<T>(List<T> ordered, Func<T, string> keySelector, string? cursor, int limit, bool descending = false)
    {
        var startIndex = 0;
        if (!string.IsNullOrEmpty(cursor))
        {
            var after = DecodeCursor(cursor);
            startIndex = descending
                ? ordered.FindIndex(item => string.CompareOrdinal(keySelector(item), after) < 0)
                : ordered.FindIndex(item => string.CompareOrdinal(keySelector(item), after) > 0);
            if (startIndex < 0)
            {
                return new Page<T>([], null);
            }
        }

        var page = ordered.Skip(startIndex).Take(limit).ToList();
        var nextCursor = startIndex + page.Count < ordered.Count ? EncodeCursor(keySelector(page[^1])) : null;
        return new Page<T>(page, nextCursor);
    }

    private static string EncodeCursor(string key) => Convert.ToBase64String(Encoding.UTF8.GetBytes(key));

    private static string DecodeCursor(string cursor) => Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
}

using FluentAssertions;
using Psps.Core.Domain;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Tests.Fakes;

namespace Psps.Core.Tests.Services;

/// <summary>Two deletes of nodes that share one blob, landing at the same time (M12 Task 6b). Trashing the
/// canonical holder promotes a live reference (DS §8.3 (a)); trashing that same reference in parallel used to
/// race the promotion: the holder's trash read the reference as live, the reference's trash committed, and
/// the promotion then wrote its stale, still-live copy of the reference back — a user-deleted object
/// survived, and <c>DeleteBucket</c> answered <c>BucketNotEmpty</c>. The other order left a TRASHED holder
/// whose object still sat at its live path, which no restore could find.
///
/// <para>Every fact here is deterministic: one operation is parked at the start of its commit transaction
/// (<see cref="InMemoryIndex.BeforeTransaction"/>), after every read it decided from, and the other runs in
/// that gap. Each operation holds its OWN copies of the rows it read, as a request with its own index context
/// does (<see cref="InMemoryIndex.SnapshotReads"/>, and a copy of the node it is handed) — with the fake's
/// shared instances, one operation would see the other's uncommitted edits and the race would look
/// different from the one production has.</para></summary>
public sealed class TrashConcurrentDedupTests
{
    private static readonly byte[] Content = "shared bytes"u8.ToArray();

    [Fact]
    public async Task A_reference_trashed_while_its_holder_is_trashed_ends_with_both_trashed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var adapter);
        var (holder, references) = await SeedAsync(harness, "/vol/x", "/vol/y");
        var reference = references[0];
        var gate = new TransactionGate(harness.Index);

        // The holder's trash reads /vol/y as its live successor, moves the object onto it, and parks right
        // before the commit that would flip is_canonical.
        var holderTrash = gate.ParkFirstTransactionOf(
            "holder", () => harness.Trash.TrashFileAsync(Copy(holder), TrashReasons.Delete, ct));
        await gate.Parked;

        // In that gap, /vol/y itself is deleted.
        var referenceTrash = gate.Run(
            "reference", () => harness.Trash.TrashFileAsync(Copy(reference), TrashReasons.Delete, ct));

        gate.Release();
        await Task.WhenAll(holderTrash, referenceTrash);

        await AssertAllTrashedAndRestorableAsync(harness, adapter, [holder, reference], ct);
    }

    [Fact]
    public async Task A_holder_trashed_while_its_reference_is_trashed_ends_with_both_trashed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var adapter);
        var (holder, references) = await SeedAsync(harness, "/vol/x", "/vol/y");
        var reference = references[0];
        var gate = new TransactionGate(harness.Index);

        // The reference's trash reads the blob (holder: /vol/x), decides it is a plain reference, and parks
        // right before marking itself trashed.
        var referenceTrash = gate.ParkFirstTransactionOf(
            "reference", () => harness.Trash.TrashFileAsync(Copy(reference), TrashReasons.Delete, ct));
        await gate.Parked;

        // In that gap the holder goes, and promotes the very reference that is on its way out.
        var holderTrash = gate.Run(
            "holder", () => harness.Trash.TrashFileAsync(Copy(holder), TrashReasons.Delete, ct));

        gate.Release();
        await Task.WhenAll(referenceTrash, holderTrash);

        await AssertAllTrashedAndRestorableAsync(harness, adapter, [holder, reference], ct);
    }

    [Fact]
    public async Task A_holder_and_two_references_trashed_concurrently_end_with_all_trashed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var adapter);
        var (holder, references) = await SeedAsync(harness, "/vol/x", "/vol/y1", "/vol/y2");
        var gate = new TransactionGate(harness.Index);

        var holderTrash = gate.ParkFirstTransactionOf(
            "holder", () => harness.Trash.TrashFileAsync(Copy(holder), TrashReasons.Delete, ct));
        await gate.Parked;

        var firstReferenceTrash = gate.Run(
            "reference-1", () => harness.Trash.TrashFileAsync(Copy(references[0]), TrashReasons.Delete, ct));
        var secondReferenceTrash = gate.Run(
            "reference-2", () => harness.Trash.TrashFileAsync(Copy(references[1]), TrashReasons.Delete, ct));

        gate.Release();
        await Task.WhenAll(holderTrash, firstReferenceTrash, secondReferenceTrash);

        await AssertAllTrashedAndRestorableAsync(harness, adapter, [holder, .. references], ct);
    }

    /// <summary><c>permanent: true</c> on the holder is the other REST delete that promotes (a reference
    /// removal, DS §8.3 (a) on the purge side). A reference trashed in its gap must not be resurrected by it
    /// either; the holder's row is gone afterwards, so the reference ends as the trashed holder.</summary>
    [Fact]
    public async Task A_reference_trashed_while_its_holder_is_permanently_deleted_ends_trashed()
    {
        var ct = TestContext.Current.CancellationToken;
        using var harness = NewHarness(out var adapter);
        var (holder, references) = await SeedAsync(harness, "/vol/x", "/vol/y");
        var reference = references[0];
        var gate = new TransactionGate(harness.Index);

        var holderDelete = gate.ParkFirstTransactionOf(
            "holder", () => harness.Namespace.DeleteAsync(VirtualPath.Parse("/vol/x"), recursive: false, permanent: true, ct));
        await gate.Parked;

        var referenceTrash = gate.Run(
            "reference", () => harness.Trash.TrashFileAsync(Copy(reference), TrashReasons.Delete, ct));

        gate.Release();
        await Task.WhenAll(holderDelete, referenceTrash);

        harness.Index.Nodes.Should().NotContainKey(holder.Id, "a permanent delete removes the row");
        await AssertAllTrashedAndRestorableAsync(harness, adapter, [reference], ct);
    }

    private static ServiceTestHarness NewHarness(out InMemoryAdapter adapter)
    {
        var harness = new ServiceTestHarness();
        harness.EnableDedup();
        var partition = harness.AddPartition("p1");
        adapter = harness.AdapterFor(partition);
        return harness;
    }

    private static async Task<(Node Holder, List<Node> References)> SeedAsync(ServiceTestHarness harness, string holderPath, params string[] referencePaths)
    {
        var holder = (await TestSupport.UploadAsync(harness, holderPath, Content)).Node;
        holder.Node.IsCanonical.Should().BeTrue();

        var references = new List<Node>();
        foreach (var path in referencePaths)
        {
            var reference = (await TestSupport.UploadAsync(harness, path, Content)).Node;
            reference.Node.IsCanonical.Should().BeFalse("identical content dedups onto the holder's blob");
            reference.Blob!.Id.Should().Be(holder.Blob!.Id);
            references.Add(reference.Node);
        }

        // From here on every read is a copy, the way each request holds its own rows.
        harness.Index.SnapshotReads = true;
        return (holder.Node, references);
    }

    /// <summary>What every interleaving must end in: each node trashed, no live node left on the blob, and
    /// the DS §3.3 holder rule intact — the holder is one of the trashed nodes, canonical, and the object sits
    /// in its <c>.psps-trash/&lt;nodeId&gt;/</c> slot, nowhere else. Then the bytes come back: the holder is
    /// restored out of its slot (§8.3 (d)) and every other node comes back as a reference (§8.3 (c)).</summary>
    private static async Task AssertAllTrashedAndRestorableAsync(
        ServiceTestHarness harness, InMemoryAdapter adapter, IReadOnlyList<Node> deleted, CancellationToken ct)
    {
        var blobId = deleted[0].BlobId!;

        foreach (var node in deleted)
        {
            harness.Index.Nodes[node.Id].State.Should().Be(NodeState.Trashed, $"{node.Path} was deleted");
        }

        harness.Index.Nodes.Values
            .Where(n => n.BlobId == blobId && n.State == NodeState.Live)
            .Should().BeEmpty("every node on the blob was deleted");

        var blob = harness.Index.Blobs[blobId];
        var holder = harness.Index.Nodes[blob.HolderNodeId];
        deleted.Select(n => n.Id).Should().Contain(holder.Id);
        var slot = $".psps-trash/{holder.Id}/{VirtualPath.Parse(holder.TrashOriginalPath!).Name}";
        adapter.Objects.Keys.Where(k => !k.EndsWith(".psps-meta.json", StringComparison.Ordinal))
            .Should().ContainSingle("the object sits in the holder's trash slot and nowhere else")
            .Which.Should().Be(slot);
        adapter.Objects[slot].Should().Equal(Content);
        blob.ProviderRef.Should().Be(slot);
        holder.TrashProviderRef.Should().Be(blob.ProviderRef);

        holder.IsCanonical.Should().BeTrue("the trashed holder keeps the canonical role");
        harness.Index.Nodes.Values
            .Where(n => n.BlobId == blobId && n.Id != holder.Id && n.IsCanonical)
            .Should().BeEmpty("exactly one node per blob is canonical");

        var restoredHolder = await harness.Trash.RestoreAsync(new RestoreRequest(holder.Id), ct);
        restoredHolder.Node.IsCanonical.Should().BeTrue();
        adapter.Objects[VirtualPath.Parse(restoredHolder.Node.Path).ToProviderPath().Value].Should().Equal(Content);

        foreach (var node in deleted.Where(n => n.Id != holder.Id))
        {
            var restored = await harness.Trash.RestoreAsync(new RestoreRequest(node.Id), ct);
            restored.Node.IsCanonical.Should().BeFalse("a live holder exists, so it comes back as a reference");
            restored.Blob!.Id.Should().Be(blobId);
        }
    }

    /// <summary>The copy a request with its own index context would hold.</summary>
    private static Node Copy(Node node) => new()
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

    /// <summary>Parks ONE named operation at the start of its first index transaction until
    /// <see cref="Release"/>. Operations are told apart by an <see cref="AsyncLocal{T}"/>, which flows into
    /// everything the operation awaits and nowhere else.</summary>
    private sealed class TransactionGate
    {
        private readonly AsyncLocal<string?> _who = new();
        private readonly TaskCompletionSource _parked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string? _target;

        public TransactionGate(InMemoryIndex index)
        {
            index.BeforeTransaction = async _ =>
            {
                if (_target is not null && string.Equals(_who.Value, _target, StringComparison.Ordinal))
                {
                    _target = null;
                    _parked.SetResult();
                    await _release.Task;
                }
            };
        }

        public Task Parked => _parked.Task;

        public Task ParkFirstTransactionOf(string name, Func<Task> operation)
        {
            _target = name;
            return Run(name, operation);
        }

        public async Task Run(string name, Func<Task> operation)
        {
            _who.Value = name;
            await operation();
        }

        public void Release() => _release.SetResult();
    }
}

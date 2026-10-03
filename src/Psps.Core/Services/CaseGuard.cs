using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions.Index;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Adapters;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>The Core case guard (ADR-0025, ADR-0031). A partition whose adapter does not set
/// <see cref="AdapterCapabilities.CaseSensitive"/> matches names case-insensitively, so it cannot hold
/// <c>report.txt</c> beside <c>Report.txt</c> even though ps-ps' tree can. Every write that puts a name on
/// such a partition through the index (a move, a copy, a folder move or copy, a trash restore and a
/// migration) asks this guard first, before anything is created, trashed or asked of a provider.
///
/// <para>Each user builds its own from its own dependencies; it holds no state.</para>
///
/// <para><b>What counts as a conflict.</b> The guard compares node NAMES from the index, never provider
/// objects: a sibling whose name equals a target segment after NFC under
/// <see cref="StringComparison.OrdinalIgnoreCase"/> but not ordinally, and that occupies one of the
/// case-insensitive partitions the operation writes on. A file occupies its blob's partition; a folder
/// occupies every partition a live file under it lives on. A dedup reference counts as occupying its own
/// path on its blob's partition, although its object sits at the holder's path: when the holder goes,
/// <see cref="BlobService"/>'s promotion moves the object onto the reference's path (M12 carry 9). Both
/// choices err toward a refusal, never toward a silent merge of two of ps-ps' names on a provider.</para></summary>
internal sealed class CaseGuard(
    INodeRepository nodes,
    IBlobRepository blobs,
    IPartitionRepository partitions,
    IAdapterRegistry adapters,
    ILogger log)
{
    private const int ChildPageSize = 5000;

    /// <summary>Refuses <paramref name="target"/> with a <see cref="ConflictException"/> when a different live
    /// node spelled the same but for letter case occupies any of <paramref name="partitions"/> that is not
    /// <see cref="AdapterCapabilities.CaseSensitive"/>. The partitions are filtered first, and nothing is read
    /// when none is left. Otherwise the target's segments are walked ONCE, from the volume down, for all of
    /// them together: each level's children are listed once, and each case-variant child's partition set is
    /// computed once and intersected with the filtered set. <paramref name="excludingNodeId"/> (the node being
    /// moved) never counts, which is what keeps a case-only rename of the node itself a rename.
    ///
    /// <para>Index-only by design: no adapter <c>StatAsync</c> fallback. What the index does not know is still
    /// caught by the adapters' own refusal of a case-only occupant, which answers <c>409</c> as well
    /// (FS §15).</para></summary>
    public async Task EnsureNoCaseSiblingAsync(
        IReadOnlyCollection<Partition> partitions,
        VirtualPath target,
        string? excludingNodeId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partitions);

        var insensitive = new Dictionary<string, Partition>(StringComparer.Ordinal);
        foreach (var partition in partitions)
        {
            if (!insensitive.ContainsKey(partition.Id) && !await IsCaseSensitiveAsync(partition, ct).ConfigureAwait(false))
            {
                insensitive[partition.Id] = partition;
            }
        }

        if (insensitive.Count == 0)
        {
            return;
        }

        string? parentId = null;
        foreach (var segment in target.Segments)
        {
            var folded = Nfc.Of(segment);
            Node? exact = null;
            string? cursor = null;
            do
            {
                var page = await nodes.ListChildrenAsync(parentId, cursor, ChildPageSize, ct).ConfigureAwait(false);
                foreach (var child in page.Items)
                {
                    if (string.Equals(child.Name, segment, StringComparison.Ordinal))
                    {
                        exact = child;
                        continue;
                    }

                    if (string.Equals(child.Id, excludingNodeId, StringComparison.Ordinal) ||
                        !string.Equals(Nfc.Of(child.Name), folded, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    foreach (var partitionId in await PartitionIdsOccupiedByAsync(child, ct).ConfigureAwait(false))
                    {
                        if (insensitive.TryGetValue(partitionId, out var occupied))
                        {
                            throw new ConflictException(
                                $"'{target}' differs only by letter case from the existing '{child.Path}' on partition '{occupied.Name}', whose provider matches names case-insensitively.");
                        }
                    }
                }

                cursor = page.NextCursor;
            }
            while (cursor is not null);

            // Nothing below a level that does not exist (or is a file) can exist either.
            if (exact is not { Kind: NodeKind.Folder })
            {
                return;
            }

            parentId = exact.Id;
        }
    }

    /// <summary>The partitions a move or copy of <paramref name="source"/> (found at <paramref name="from"/>)
    /// writes on: a file's blob partition (a file with no content has no object anywhere, so none), and for a
    /// folder every partition a live file under it lives on. A folder with no files under it is pure index
    /// work and puts nothing on any provider.</summary>
    public async Task<IReadOnlyList<Partition>> PartitionsOfAsync(Node source, VirtualPath from, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);

        IReadOnlyList<string> partitionIds = source.Kind == NodeKind.File
            ? await PartitionIdsOccupiedByAsync(source, ct).ConfigureAwait(false)
            : await nodes.ListPartitionIdsUnderAsync(from, ct).ConfigureAwait(false);

        var found = new List<Partition>(partitionIds.Count);
        foreach (var partitionId in partitionIds)
        {
            if (await partitions.GetByIdAsync(partitionId, ct).ConfigureAwait(false) is { } partition)
            {
                found.Add(partition);
            }
        }

        return found;
    }

    /// <summary>Whether <paramref name="partition"/>'s adapter sets <see cref="AdapterCapabilities.CaseSensitive"/>.
    /// An adapter that cannot be built right now counts as case-INSENSITIVE, the safe default LocalFs' own
    /// probe falls back to: the guard reads only the index, so the worst it costs is a refusal a
    /// case-sensitive provider would not have needed, while the partition is unreachable anyway. It is logged
    /// at Warning, so an operator whose writes are refused this way can see why.</summary>
    public async Task<bool> IsCaseSensitiveAsync(Partition partition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(partition);

        try
        {
            var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);
            return adapter.Capabilities.HasFlag(AdapterCapabilities.CaseSensitive);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(
                ex,
                "Could not build the adapter for partition {Partition}; the case guard treats it as case-insensitive",
                partition.Name);
            return false;
        }
    }

    /// <summary>The partitions <paramref name="node"/> has anything on: a file's blob partition (a reference
    /// included, see the class remarks), or every partition a live file under a folder lives on.</summary>
    private async Task<IReadOnlyList<string>> PartitionIdsOccupiedByAsync(Node node, CancellationToken ct)
    {
        if (node.Kind == NodeKind.File)
        {
            var blob = node.BlobId is null ? null : await blobs.GetByIdAsync(node.BlobId, ct).ConfigureAwait(false);
            return blob is null ? [] : [blob.PartitionId];
        }

        return await nodes.ListPartitionIdsUnderAsync(VirtualPath.Parse(node.Path), ct).ConfigureAwait(false);
    }
}

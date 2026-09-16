using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Placement;

namespace Psps.Core.Services.Rebalance;

/// <summary>The rebalance PLANNER (FS §9, DS §8.6) — pure: same inputs, same plan; no index, no provider, no
/// clock, nothing to mock. Turning a plan into moves is <see cref="RebalanceService"/>'s and the
/// <c>rebalance</c> job's business.
///
/// <para>Both modes work on a SIMULATED copy of the partitions' usage, updated as each move is planned, so a
/// plan never promises the same free bytes twice — which is the difference between a plan an operator can
/// apply and a list of moves the first few of which fill the destination up.</para></summary>
public static class RebalancePlanner
{
    /// <summary>FS §9 <c>rules</c>: re-home existing content after the rules were edited. A blob moves only
    /// when the rule that matches its live path names a DIFFERENT partition in its explicit
    /// <c>targets</c> — the fallback ordering, which is what places a new upload when no target has room,
    /// never moves anything that already exists, because "most-free" is a tie-breaker and not an instruction.
    ///
    /// <para>A blob whose holder is trashed is left alone: it has no live path to evaluate a rule against,
    /// and its trash slot is not one.</para></summary>
    public static IReadOnlyList<RebalanceMove> Rules(
        IReadOnlyList<RebalanceBlob> blobs,
        IReadOnlyList<PartitionSnapshot> partitions,
        IReadOnlyList<PlacementRule> rules)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentNullException.ThrowIfNull(rules);

        var engine = new PlacementEngine();
        var used = partitions.ToDictionary(p => p.Id, p => p.UsedBytes, StringComparer.Ordinal);
        var moves = new List<RebalanceMove>();

        foreach (var blob in blobs)
        {
            if (blob.LivePath is not { } livePath)
            {
                continue;
            }

            VirtualPath path;
            try
            {
                path = VirtualPath.Parse(livePath);
            }
            catch (InvalidPathException)
            {
                // One damaged holder row is not a reason to refuse the operator a plan for the other
                // thousands of blobs; the scrub is what reports it.
                continue;
            }

            var simulated = Simulate(partitions, used);
            var request = new PlacementRequest(path, blob.Size, null, blob.PartitionId);
            var result = engine.Choose(request, simulated, rules);

            // No rule at all means the built-in default, which is pure fallback: it has no opinion about
            // where this blob should live, so it is not a reason to move it.
            if (result.MatchedRule is not { } rule)
            {
                continue;
            }

            var explicitTargets = PlacementEngine.ExplicitTargets(rule, simulated)
                .Select(p => p.Id)
                .ToHashSet(StringComparer.Ordinal);

            if (explicitTargets.Contains(blob.PartitionId))
            {
                continue;
            }

            // The first candidate the engine offers that the rule actually NAMED. Candidates are already in
            // the engine's order, so this is the rule's own preference, filtered by state and free space.
            var target = result.Candidates.FirstOrDefault(c => explicitTargets.Contains(c.Partition.Id));
            if (target is null)
            {
                continue;
            }

            moves.Add(new RebalanceMove(blob.BlobId, blob.PartitionId, target.Partition.Id, blob.Size));
            Move(used, blob.PartitionId, target.Partition.Id, blob.Size);
        }

        return moves;
    }

    /// <summary>FS §9 <c>even</c>: equalise fill PERCENTAGE across the active partitions. Greedy per DS §8.6 —
    /// repeatedly move a blob from the fullest partition to the emptiest one that has room, largest blob
    /// first, until every partition is within <paramref name="tolerance"/> of the others or no move improves
    /// the spread.
    ///
    /// <para>Eligibility is narrow on purpose. A partition that is not <c>active</c> is not a destination
    /// (placement would refuse it) and not a source (a drain is what empties one). A partition whose
    /// effective capacity is unknown has no fill percentage at all, so it can be neither: its blobs stay
    /// where they are. Headroom and existing reservations are subtracted from what a destination can take, so
    /// a plan never fills a partition past the line uploads respect.</para>
    ///
    /// <para>Every move is checked against the spread it would leave, and only a STRICT improvement is
    /// planned; each blob is moved at most once, which is what bounds the loop.</para></summary>
    public static IReadOnlyList<RebalanceMove> Even(
        IReadOnlyList<RebalanceBlob> blobs,
        IReadOnlyList<PartitionSnapshot> partitions,
        double tolerance = 0.02)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(partitions);

        var eligible = partitions
            .Where(p => p.State == PartitionState.Active && p.CapacityBytes is > 0)
            .ToDictionary(p => p.Id, StringComparer.Ordinal);

        if (eligible.Count < 2)
        {
            return [];
        }

        var used = eligible.ToDictionary(p => p.Key, p => p.Value.UsedBytes, StringComparer.Ordinal);
        var movable = eligible.Keys.ToDictionary(id => id, _ => new List<RebalanceBlob>(), StringComparer.Ordinal);

        foreach (var blob in blobs.Where(b => b.Size > 0))
        {
            if (movable.TryGetValue(blob.PartitionId, out var onPartition))
            {
                onPartition.Add(blob);
            }
        }

        foreach (var onPartition in movable.Values)
        {
            onPartition.Sort((a, b) =>
            {
                var bySize = b.Size.CompareTo(a.Size);
                return bySize != 0 ? bySize : string.CompareOrdinal(a.BlobId, b.BlobId);
            });
        }

        var moves = new List<RebalanceMove>();
        var limit = blobs.Count;

        // Each iteration plans at most one move and removes that blob from consideration, so the loop cannot
        // run longer than there are blobs.
        for (var i = 0; i < limit; i++)
        {
            if (NextMove(eligible, used, movable, Math.Max(0, tolerance)) is not { } move)
            {
                break;
            }

            moves.Add(move);
            movable[move.From].RemoveAll(b => string.Equals(b.BlobId, move.BlobId, StringComparison.Ordinal));
            Move(used, move.From, move.To, move.Size);
        }

        return moves;
    }

    /// <summary>The next move worth making, or null when the set is inside the tolerance or nothing left
    /// improves it. Sources are tried fullest first and destinations emptiest first, so the obvious move is
    /// the one that gets found; the loop only carries on past them when the fullest partition's blobs do not
    /// fit where they should go.</summary>
    private static RebalanceMove? NextMove(
        IReadOnlyDictionary<string, PartitionSnapshot> eligible,
        IReadOnlyDictionary<string, long> used,
        IReadOnlyDictionary<string, List<RebalanceBlob>> movable,
        double tolerance)
    {
        var fill = eligible.Keys.ToDictionary(id => id, id => Fill(eligible[id], used[id]), StringComparer.Ordinal);
        var spread = fill.Values.Max() - fill.Values.Min();
        if (spread <= tolerance)
        {
            return null;
        }

        var fullestFirst = fill.OrderByDescending(f => f.Value).ThenBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key).ToList();
        var emptiestFirst = Enumerable.Reverse(fullestFirst).ToList();

        foreach (var from in fullestFirst)
        {
            var candidates = movable[from];
            if (candidates.Count == 0)
            {
                continue;
            }

            foreach (var to in emptiestFirst)
            {
                if (string.Equals(from, to, StringComparison.Ordinal) || fill[to] >= fill[from])
                {
                    continue;
                }

                var room = (eligible[to] with { UsedBytes = used[to] }).FreeBytes ?? 0;
                if (room <= 0)
                {
                    continue;
                }

                // The bytes that would put these two at the same fill. A blob no bigger than that always
                // narrows the gap between them; the smallest blob on the source is the fallback for when
                // even that is too big a step, and both are checked against the spread they really leave.
                var ideal = ((double)used[from] * eligible[to].CapacityBytes!.Value - (double)used[to] * eligible[from].CapacityBytes!.Value)
                    / (eligible[from].CapacityBytes!.Value + eligible[to].CapacityBytes!.Value);
                var largestUseful = LargestAtMost(candidates, (long)Math.Min(ideal, room));
                var smallest = candidates[^1].Size <= room ? candidates[^1] : null;

                foreach (var blob in new[] { largestUseful, smallest })
                {
                    if (blob is not null && Improves(eligible, used, fill, spread, from, to, blob.Size))
                    {
                        return new RebalanceMove(blob.BlobId, from, to, blob.Size);
                    }
                }
            }
        }

        return null;
    }

    /// <summary>Whether moving <paramref name="size"/> bytes leaves the whole set strictly closer together.
    /// Measured over every eligible partition, not just the pair: a move that equalises two partitions by
    /// making a third the new outlier is not an improvement.</summary>
    private static bool Improves(
        IReadOnlyDictionary<string, PartitionSnapshot> eligible,
        IReadOnlyDictionary<string, long> used,
        IReadOnlyDictionary<string, double> fill,
        double spread,
        string from,
        string to,
        long size)
    {
        var after = fill.ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
        after[from] = Fill(eligible[from], used[from] - size);
        after[to] = Fill(eligible[to], used[to] + size);
        return after.Values.Max() - after.Values.Min() < spread;
    }

    /// <summary>The largest blob no bigger than <paramref name="ceiling"/>, or null when every blob is bigger.
    /// The list is sorted by size descending, so this is a binary search for the first one that fits.</summary>
    private static RebalanceBlob? LargestAtMost(List<RebalanceBlob> sortedBySizeDescending, long ceiling)
    {
        var low = 0;
        var high = sortedBySizeDescending.Count;

        while (low < high)
        {
            var mid = low + ((high - low) / 2);
            if (sortedBySizeDescending[mid].Size <= ceiling)
            {
                high = mid;
            }
            else
            {
                low = mid + 1;
            }
        }

        return low < sortedBySizeDescending.Count ? sortedBySizeDescending[low] : null;
    }

    private static double Fill(PartitionSnapshot partition, long used) => (double)used / partition.CapacityBytes!.Value;

    private static void Move(Dictionary<string, long> used, string from, string to, long size)
    {
        if (used.ContainsKey(from))
        {
            used[from] -= size;
        }

        if (used.ContainsKey(to))
        {
            used[to] += size;
        }
    }

    /// <summary>The partitions as they would stand with the moves planned so far already made.</summary>
    private static IReadOnlyList<PartitionSnapshot> Simulate(IReadOnlyList<PartitionSnapshot> partitions, IReadOnlyDictionary<string, long> used) =>
        [.. partitions.Select(p => used.TryGetValue(p.Id, out var bytes) ? p with { UsedBytes = bytes } : p)];
}

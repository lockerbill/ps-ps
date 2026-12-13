using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Placement;

/// <summary>Pure placement algorithm (FS §5.4, DS §8.1). DS §8.1 declares an <c>IClock</c> dependency; the
/// algorithm below never consults wall-clock time (nothing is time-based), so it is omitted here.</summary>
public sealed class PlacementEngine
{
    public PlacementResult Choose(PlacementRequest request, IReadOnlyList<PartitionSnapshot> partitions, IReadOnlyList<PlacementRule> rules)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(partitions);
        ArgumentNullException.ThrowIfNull(rules);

        var byId = partitions.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var byName = partitions.ToDictionary(p => p.Name, StringComparer.Ordinal);

        if (request.OverridePartition is { } overrideRef)
        {
            var overridden = ResolvePartition(overrideRef, byId, byName);
            if (overridden is null)
            {
                return new PlacementResult(null, [], []);
            }

            var (overrideCandidates, overrideRejected) = Filter([overridden], request);
            return new PlacementResult(null, overrideCandidates, overrideRejected);
        }

        var rule = FindMatchingRule(request.Path, request.Size, rules);
        var targets = rule?.Targets ?? [];
        var fallback = rule?.Fallback ?? RuleFallback.MostFree;

        var expanded = ExpandTargets(targets, partitions, byId, byName);
        if (fallback == RuleFallback.MostFree)
        {
            expanded.AddRange(OrderedActive(partitions));
        }

        var deduped = Dedupe(expanded);
        var (candidates, rejected) = Filter(deduped, request);

        if (fallback == RuleFallback.Fail)
        {
            var targetIds = new HashSet<string>(deduped.Select(p => p.Id), StringComparer.Ordinal);
            foreach (var p in OrderedActive(partitions))
            {
                if (!targetIds.Contains(p.Id))
                {
                    rejected.Add(new Rejected(p, $"not a target of rule {rule!.Name}"));
                }
            }
        }

        return new PlacementResult(rule, candidates, rejected);
    }

    /// <summary>Unknown partition/tag names, <c>fallback: fail</c> with empty targets, a target with both or
    /// neither of partition/tag, an invalid glob, minSize &gt; maxSize, negative sizes, duplicate rule names and
    /// an empty name are all reported. Ordinal gaps are not errors.</summary>
    public static IReadOnlyList<string> Validate(IReadOnlyList<PlacementRule> rules, IReadOnlyList<PartitionSnapshot> partitions) =>
        RuleValidation.Validate(rules, partitions);

    /// <summary>The partitions <paramref name="rule"/> names EXPLICITLY, in the order FS §5.4 step 2 expands
    /// them — and without the fallback tail that step then appends. A rebalance needs exactly that
    /// distinction: fallback ordering places a new upload, but it must never be the reason existing content
    /// is moved (FS §9), so the planner has to be able to ask which partitions the rule itself named.
    /// Unresolvable names contribute nothing, the same way <see cref="Choose"/> drops them.</summary>
    public static IReadOnlyList<PartitionSnapshot> ExplicitTargets(PlacementRule rule, IReadOnlyList<PartitionSnapshot> partitions)
    {
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentNullException.ThrowIfNull(partitions);

        var byId = partitions.ToDictionary(p => p.Id, StringComparer.Ordinal);
        var byName = partitions.ToDictionary(p => p.Name, StringComparer.Ordinal);
        return Dedupe(ExpandTargets(rule.Targets, partitions, byId, byName));
    }

    private static (List<Candidate> Candidates, List<Rejected> Rejected) Filter(IReadOnlyList<PartitionSnapshot> ordered, PlacementRequest request)
    {
        var candidates = new List<Candidate>();
        var rejected = new List<Rejected>();

        foreach (var p in ordered)
        {
            if (p.State != PartitionState.Active)
            {
                rejected.Add(new Rejected(p, $"state {StateText(p.State)}"));
                continue;
            }

            if (request.ExcludePartitionId is { } exclude && string.Equals(p.Id, exclude, StringComparison.Ordinal))
            {
                rejected.Add(new Rejected(p, "excluded"));
                continue;
            }

            if (request.Size is { } size && p.FreeBytes is { } free && free < size)
            {
                rejected.Add(new Rejected(p, $"free {ByteSize.Format(free)} < {ByteSize.Format(size)}"));
                continue;
            }

            candidates.Add(new Candidate(p, p.FreeBytes));
        }

        return (candidates, rejected);
    }

    private static PlacementRule? FindMatchingRule(VirtualPath path, long? size, IReadOnlyList<PlacementRule> rules)
    {
        foreach (var rule in rules.OrderBy(r => r.Ordinal))
        {
            if (rule.Enabled && Matches(rule.Match, path, size))
            {
                return rule;
            }
        }

        return null;
    }

    private static bool Matches(RuleMatch match, VirtualPath path, long? size)
    {
        if (match.PathPrefix is { } prefix && !path.Value.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (match.PathGlob is { } glob && !GlobMatcher.IsMatch(glob, path.Value))
        {
            return false;
        }

        if (match.Extensions is { Count: > 0 } extensions && !MatchesExtension(path.Name, extensions))
        {
            return false;
        }

        if (match.MinSize is { } min && (size is not { } sMin || sMin < min))
        {
            return false;
        }

        if (match.MaxSize is { } max && (size is not { } sMax || sMax > max))
        {
            return false;
        }

        return true;
    }

    private static bool MatchesExtension(string name, IReadOnlyList<string> extensions)
    {
        var dot = name.LastIndexOf('.');
        if (dot < 0)
        {
            return false;
        }

        var ext = name[(dot + 1)..];
        foreach (var candidate in extensions)
        {
            if (string.Equals(candidate, ext, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static List<PartitionSnapshot> ExpandTargets(
        IReadOnlyList<RuleTarget> targets,
        IReadOnlyList<PartitionSnapshot> partitions,
        IReadOnlyDictionary<string, PartitionSnapshot> byId,
        IReadOnlyDictionary<string, PartitionSnapshot> byName)
    {
        var result = new List<PartitionSnapshot>();

        foreach (var target in targets)
        {
            if (target.Partition is { } partitionRef)
            {
                var resolved = ResolvePartition(partitionRef, byId, byName);
                if (resolved is not null)
                {
                    result.Add(resolved);
                }
            }
            else if (target.Tag is { } tag)
            {
                result.AddRange(partitions.Where(p => p.Tags.Contains(tag, StringComparer.Ordinal)).OrderBy(p => p, Order));
            }
        }

        return result;
    }

    private static PartitionSnapshot? ResolvePartition(
        string idOrName,
        IReadOnlyDictionary<string, PartitionSnapshot> byId,
        IReadOnlyDictionary<string, PartitionSnapshot> byName)
    {
        if (byId.TryGetValue(idOrName, out var byIdMatch))
        {
            return byIdMatch;
        }

        return byName.TryGetValue(idOrName, out var byNameMatch) ? byNameMatch : null;
    }

    private static List<PartitionSnapshot> Dedupe(IEnumerable<PartitionSnapshot> partitions)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<PartitionSnapshot>();

        foreach (var p in partitions)
        {
            if (seen.Add(p.Id))
            {
                result.Add(p);
            }
        }

        return result;
    }

    private static List<PartitionSnapshot> OrderedActive(IReadOnlyList<PartitionSnapshot> partitions) =>
        [.. partitions.Where(p => p.State == PartitionState.Active).OrderBy(p => p, Order)];

    /// <summary>free desc (null free = +∞ first), then Priority desc, then Name ordinal asc.</summary>
    private static readonly IComparer<PartitionSnapshot> Order = Comparer<PartitionSnapshot>.Create((a, b) =>
    {
        var free = CompareFreeDescending(a.FreeBytes, b.FreeBytes);
        if (free != 0)
        {
            return free;
        }

        var priority = b.Priority.CompareTo(a.Priority);
        return priority != 0 ? priority : string.CompareOrdinal(a.Name, b.Name);
    });

    private static int CompareFreeDescending(long? a, long? b)
    {
        if (a is null && b is null)
        {
            return 0;
        }

        if (a is null)
        {
            return -1; // null = +infinity, sorts first
        }

        if (b is null)
        {
            return 1;
        }

        return b.Value.CompareTo(a.Value);
    }

    private static string StateText(PartitionState state) => state switch
    {
        PartitionState.Active => "active",
        PartitionState.ReadOnly => "readonly",
        PartitionState.Draining => "draining",
        PartitionState.Disabled => "disabled",
        PartitionState.Unreachable => "unreachable",
        _ => state.ToString(),
    };
}

namespace Psps.Core.Placement;

/// <summary>Backs <see cref="PlacementEngine.Validate"/> (kept in its own file for size; the public entry
/// point stays on <see cref="PlacementEngine"/> per DS §8.1).</summary>
public static class RuleValidation
{
    public static IReadOnlyList<string> Validate(IReadOnlyList<PlacementRule> rules, IReadOnlyList<PartitionSnapshot> partitions)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(partitions);

        var partitionIds = new HashSet<string>(partitions.Select(p => p.Id), StringComparer.Ordinal);
        var partitionNames = new HashSet<string>(partitions.Select(p => p.Name), StringComparer.Ordinal);
        var tags = new HashSet<string>(partitions.SelectMany(p => p.Tags), StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.Ordinal);

        var problems = new List<string>();

        foreach (var rule in rules)
        {
            var label = string.IsNullOrEmpty(rule.Name) ? $"<ordinal {rule.Ordinal}>" : rule.Name;

            if (string.IsNullOrEmpty(rule.Name))
            {
                problems.Add($"rule {label}: name is required");
            }
            else if (!seenNames.Add(rule.Name))
            {
                problems.Add($"duplicate rule name '{rule.Name}'");
            }

            ValidateGlob(rule, label, problems);
            ValidateSizes(rule, label, problems);
            ValidateTargets(rule, label, partitionIds, partitionNames, tags, problems);
        }

        return problems;
    }

    private static void ValidateGlob(PlacementRule rule, string label, List<string> problems)
    {
        if (rule.Match.PathGlob is not { } glob)
        {
            return;
        }

        try
        {
            GlobMatcher.ToRegex(glob);
        }
        catch (ArgumentException ex)
        {
            problems.Add($"rule '{label}': invalid glob '{glob}': {ex.Message}");
        }
    }

    private static void ValidateSizes(PlacementRule rule, string label, List<string> problems)
    {
        if (rule.Match.MinSize is { } min && min < 0)
        {
            problems.Add($"rule '{label}': minSize must not be negative");
        }

        if (rule.Match.MaxSize is { } max && max < 0)
        {
            problems.Add($"rule '{label}': maxSize must not be negative");
        }

        if (rule.Match.MinSize is { } minSize && rule.Match.MaxSize is { } maxSize && minSize > maxSize)
        {
            problems.Add($"rule '{label}': minSize > maxSize");
        }
    }

    private static void ValidateTargets(
        PlacementRule rule,
        string label,
        HashSet<string> partitionIds,
        HashSet<string> partitionNames,
        HashSet<string> tags,
        List<string> problems)
    {
        if (rule.Fallback == RuleFallback.Fail && rule.Targets.Count == 0)
        {
            problems.Add($"rule '{label}': fallback 'fail' requires at least one target");
        }

        foreach (var target in rule.Targets)
        {
            var hasPartition = target.Partition is not null;
            var hasTag = target.Tag is not null;

            if (hasPartition == hasTag)
            {
                problems.Add($"rule '{label}': target must have exactly one of partition or tag");
                continue;
            }

            if (hasPartition && !partitionIds.Contains(target.Partition!) && !partitionNames.Contains(target.Partition!))
            {
                problems.Add($"rule '{label}': unknown partition '{target.Partition}'");
            }

            if (hasTag && !tags.Contains(target.Tag!))
            {
                problems.Add($"rule '{label}': no partition has tag '{target.Tag}'");
            }
        }
    }
}

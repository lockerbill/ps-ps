using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Placement;

namespace Psps.Core.Services;

/// <summary>The in-memory placement rule cache (DS §8.1: "cached in memory by IRuleStore with invalidation
/// on PUT"). Rules change only through <c>PUT /v1/rules</c> but are read on every placement decision, so the
/// list is held process-wide while <see cref="RuleStore"/> — which needs the request-scoped repositories to
/// fill it — stays scoped. Keeping the two apart is what lets the cache be a singleton without Core ever
/// referencing a DI package (see the M2 ledger ruling).</summary>
public sealed class RuleCache
{
    private readonly Lock _gate = new();
    private IReadOnlyList<PlacementRule>? _rules;

    /// <summary>The cached list, or null when nothing has been loaded since the last
    /// <see cref="Invalidate"/>.</summary>
    public IReadOnlyList<PlacementRule>? Current
    {
        get
        {
            lock (_gate)
            {
                return _rules;
            }
        }
    }

    public void Set(IReadOnlyList<PlacementRule> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        lock (_gate)
        {
            _rules = rules;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _rules = null;
        }
    }
}

/// <summary>Reads and replaces the placement rule list (FS §5.3). Reads are served from
/// <see cref="RuleCache"/>; a replace validates against the current partitions before it writes.</summary>
public interface IRuleStore
{
    /// <summary>The enabled and disabled rules in ordinal order, from the cache when it is warm.</summary>
    Task<IReadOnlyList<PlacementRule>> GetAsync(CancellationToken ct);

    /// <summary>Validates <paramref name="rules"/> with <see cref="PlacementEngine.Validate"/> against the
    /// current partitions, then atomically replaces the whole list and refreshes the cache. Throws
    /// <see cref="RuleValidationException"/> (<c>Details["problems"]</c>) without writing anything when
    /// validation fails.</summary>
    Task ReplaceAsync(IReadOnlyList<PlacementRule> rules, CancellationToken ct);

    /// <summary>Drops the cached list so the next <see cref="GetAsync"/> reloads it.</summary>
    void Invalidate();
}

/// <inheritdoc cref="IRuleStore"/>
public sealed class RuleStore(IPlacementRuleRepository rules, IPartitionRepository partitions, RuleCache cache) : IRuleStore
{
    public async Task<IReadOnlyList<PlacementRule>> GetAsync(CancellationToken ct)
    {
        if (cache.Current is { } cached)
        {
            return cached;
        }

        // A concurrent miss just loads twice and both callers publish the same list; a lock held across the
        // database read would be worse (the whole point of the cache is that placement never waits on it).
        var loaded = await rules.GetAllAsync(ct).ConfigureAwait(false);
        cache.Set(loaded);
        return loaded;
    }

    public async Task ReplaceAsync(IReadOnlyList<PlacementRule> newRules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(newRules);

        var snapshots = (await partitions.GetAllAsync(ct).ConfigureAwait(false))
            .Select(PartitionSnapshot.From)
            .ToList();

        var problems = PlacementEngine.Validate(newRules, snapshots);
        if (problems.Count > 0)
        {
            throw new RuleValidationException($"{problems.Count} rule problem(s): {string.Join("; ", problems)}")
            {
                Details = new Dictionary<string, object?> { ["problems"] = problems },
            };
        }

        await rules.ReplaceAllAsync(newRules, ct).ConfigureAwait(false);

        // Re-read rather than caching what was passed in: the repository assigns the `r_` ids and renumbers
        // the ordinals, so only the stored list is what placement must evaluate.
        cache.Invalidate();
        cache.Set(await rules.GetAllAsync(ct).ConfigureAwait(false));
    }

    public void Invalidate() => cache.Invalidate();
}

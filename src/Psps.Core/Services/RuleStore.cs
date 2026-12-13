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
    private long _version;

    /// <summary>The cached list (null when nothing is cached) together with the version it was read at.
    /// A filler passes that version back to <see cref="TrySet"/> so a load that started before an
    /// intervening replace cannot publish what it read.</summary>
    public (IReadOnlyList<PlacementRule>? Rules, long Version) Read()
    {
        lock (_gate)
        {
            return (_rules, _version);
        }
    }

    /// <summary>Publishes <paramref name="rules"/> only if nothing has invalidated or replaced the cache
    /// since <paramref name="expectedVersion"/> was read. Returns false when the value was stale and has
    /// been dropped — the caller still returns what it read, it just does not poison the cache with it.</summary>
    public bool TrySet(IReadOnlyList<PlacementRule> rules, long expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(rules);

        lock (_gate)
        {
            if (_version != expectedVersion)
            {
                return false;
            }

            _rules = rules;
            return true;
        }
    }

    /// <summary>Drops the cached list and bumps the version, so any load already in flight is refused by
    /// <see cref="TrySet"/>.</summary>
    public void Invalidate()
    {
        lock (_gate)
        {
            _rules = null;
            _version++;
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
        var (cached, version) = cache.Read();
        if (cached is not null)
        {
            return cached;
        }

        // No lock across the database read — the whole point of the cache is that placement never waits on
        // it — so the version read above is what makes that safe: a replace that commits while this load is
        // in flight bumps it, and the publish below is then refused rather than resurrecting the old list.
        // This caller still uses what it read; it is only as stale as the request that started before the
        // replace, which is what any cache allows.
        var loaded = await rules.GetAllAsync(ct).ConfigureAwait(false);
        cache.TrySet(loaded, version);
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

        // Invalidate first (which bumps the version, refusing any load already in flight), then re-read
        // rather than caching what was passed in: the repository assigns the `r_` ids and renumbers the
        // ordinals, so only the stored list is what placement must evaluate.
        cache.Invalidate();
        var (_, version) = cache.Read();
        cache.TrySet(await rules.GetAllAsync(ct).ConfigureAwait(false), version);
    }

    public void Invalidate() => cache.Invalidate();
}

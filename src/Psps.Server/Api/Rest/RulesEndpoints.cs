using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Placement;
using Psps.Core.Services;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>GET/PUT /v1/rules</c>, <c>GET /v1/rules/evaluate</c> (FS §5.3, §5.6, §13; contracts.md "Rules
/// API"). Reads go through <see cref="IRuleStore"/> (cached); <c>PUT</c> validates and replaces the whole list
/// atomically, throwing <see cref="RuleValidationException"/> (mapped to 400 <c>RuleValidation</c> by
/// <see cref="PspsExceptionHandler"/>) without writing anything on a validation failure.</summary>
public static class RulesEndpoints
{
    public static IEndpointRouteBuilder MapRulesEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/rules").WithTags("rules");

        group.MapGet("/", ListAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("ListRules");
        group.MapPut("/", ReplaceAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("ReplaceRules");
        group.MapGet("/evaluate", EvaluateAsync).RequireAuthorization(ScopePolicies.ReadOnly).WithName("EvaluateRules");

        return app;
    }

    private static async Task<IResult> ListAsync(IRuleStore ruleStore, CancellationToken ct)
    {
        var rules = await ruleStore.GetAsync(ct).ConfigureAwait(false);
        return Results.Ok(new RuleSetJson([.. rules.Select(ToJson)]));
    }

    private static async Task<IResult> ReplaceAsync(RulesPutRequest? body, IRuleStore ruleStore, CancellationToken ct)
    {
        if (body?.Rules is null)
        {
            throw new ValidationException("'rules' is required.");
        }

        var domainRules = body.Rules.Select(ToDomain).ToList();
        await ruleStore.ReplaceAsync(domainRules, ct).ConfigureAwait(false);

        var stored = await ruleStore.GetAsync(ct).ConfigureAwait(false);
        return Results.Ok(new RuleSetJson([.. stored.Select(ToJson)]));
    }

    private static async Task<IResult> EvaluateAsync(
        string? path,
        long? size,
        IPartitionRepository partitions,
        IRuleStore ruleStore,
        PlacementEngine engine,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(path))
        {
            throw new ValidationException("path is required");
        }

        var vp = VirtualPath.Parse(path);

        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        var snapshots = all.Select(PartitionSnapshot.From).ToList();
        var rules = await ruleStore.GetAsync(ct).ConfigureAwait(false);

        // A dry run never reserves anything and must never throw InsufficientStorage for an empty candidate
        // list, so the engine is called directly rather than through PlacementService.ChooseAsync (which
        // throws on exactly that — see task-4-brief.md).
        var request = new PlacementRequest(vp, size, null, null);
        var result = engine.Choose(request, snapshots, rules);

        var matchedRule = result.MatchedRule is { } rule ? new EvaluateRuleRefJson(rule.Id, rule.Name) : null;
        var candidates = result.Candidates
            .Select(c => new EvaluateCandidateJson(new PartitionRefJson(c.Partition.Id, c.Partition.Name), c.FreeBytes))
            .ToList();
        var rejected = result.Rejected
            .Select(r => new EvaluateRejectedJson(new PartitionRefJson(r.Partition.Id, r.Partition.Name), r.Reason))
            .ToList();

        return Results.Ok(new EvaluateResponseJson(matchedRule, candidates, rejected));
    }

    private static RuleJson ToJson(PlacementRule rule) => new(
        rule.Id,
        rule.Ordinal,
        rule.Name,
        rule.Enabled,
        new RuleMatchJson(rule.Match.PathPrefix, rule.Match.PathGlob, rule.Match.Extensions, rule.Match.MinSize, rule.Match.MaxSize),
        [.. rule.Targets.Select(t => new RuleTargetJson(t.Partition, t.Tag))],
        FallbackText(rule.Fallback));

    /// <summary>Id is left empty and ordinal 0 — <see cref="IRuleStore.ReplaceAsync"/> (via
    /// <c>IPlacementRuleRepository.ReplaceAllAsync</c>) assigns the real <c>r_</c> id and renumbers ordinals
    /// 0..n-1 in list order (contracts.md "Rules API"). Anything else <see cref="RuleValidation"/> would flag
    /// (missing name, bad target, ...) is left for that validation pass rather than rejected here.</summary>
    private static PlacementRule ToDomain(RuleInputJson input)
    {
        var match = input.Match is { } m
            ? new RuleMatch(m.PathPrefix, m.PathGlob, m.Extensions, m.MinSize, m.MaxSize)
            : new RuleMatch(null, null, null, null, null);
        var targets = input.Targets?.Select(t => new RuleTarget(t.Partition, t.Tag)).ToList() ?? [];
        var fallback = ParseFallback(input.Fallback);

        return new PlacementRule(string.Empty, 0, input.Name ?? string.Empty, input.Enabled ?? true, match, targets, fallback);
    }

    private static RuleFallback ParseFallback(string? text) => text switch
    {
        null => RuleFallback.MostFree,
        "most-free" => RuleFallback.MostFree,
        "fail" => RuleFallback.Fail,
        _ => throw new ValidationException($"unknown fallback '{text}' (expected 'most-free' or 'fail')."),
    };

    private static string FallbackText(RuleFallback fallback) => fallback switch
    {
        RuleFallback.MostFree => "most-free",
        RuleFallback.Fail => "fail",
        _ => throw new ArgumentOutOfRangeException(nameof(fallback), fallback, "Unknown placement rule fallback."),
    };
}

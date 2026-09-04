using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Placement;

namespace Psps.Core.Services;

/// <summary>What <see cref="PlacementService.ChooseAsync"/> decided: the raw engine
/// <see cref="PlacementResult"/> (matched rule, candidates, rejections — for diagnostics and the rules API)
/// plus the candidate partitions as domain objects, in the engine's preference order. Never empty:
/// <see cref="PlacementService.ChooseAsync"/> throws instead of returning nothing to try.</summary>
public sealed record PlacementDecision(PlacementResult Result, IReadOnlyList<Partition> Candidates);

/// <summary>The stateful wrapper around the pure <see cref="PlacementEngine"/> (DS §8.1): loads the
/// partitions and the rule list, runs FS §5.4 steps 1-5, and turns "no candidates" into the FS §15 error the
/// HTTP layer maps. Step 6 (reserve + prepare + fall back) belongs to the caller —
/// <see cref="UploadService"/> — because only it knows when the request body starts flowing.</summary>
public sealed class PlacementService(IPartitionRepository partitions, IRuleStore rules, PlacementEngine engine)
{
    public async Task<PlacementDecision> ChooseAsync(
        VirtualPath path,
        long? size,
        string? overridePartition,
        string? excludePartitionId,
        CancellationToken ct)
    {
        var all = await partitions.GetAllAsync(ct).ConfigureAwait(false);
        var snapshots = all.Select(PartitionSnapshot.From).ToList();
        var ruleList = await rules.GetAsync(ct).ConfigureAwait(false);

        var request = new PlacementRequest(path, size, overridePartition, excludePartitionId);
        var result = engine.Choose(request, snapshots, ruleList);

        if (result.Candidates.Count == 0)
        {
            throw NoCandidates(result, size, overridePartition);
        }

        var byId = all.ToDictionary(p => p.Id, StringComparer.Ordinal);
        return new PlacementDecision(result, [.. result.Candidates.Select(c => byId[c.Partition.Id])]);
    }

    /// <summary>The FS §15 <c>details.rejected</c> shape: <c>[ { partition, reason } ]</c>. Shared with
    /// <see cref="UploadService"/>, which appends its own prepare-step failures to the engine's list.</summary>
    public static List<object?> RejectionDetails(IEnumerable<Rejected> rejected)
    {
        ArgumentNullException.ThrowIfNull(rejected);

        return [.. rejected.Select(r => Rejection(r.Partition.Name, r.Reason))];
    }

    public static Dictionary<string, object?> Rejection(string partition, string reason) =>
        new(StringComparer.Ordinal) { ["partition"] = partition, ["reason"] = reason };

    /// <summary>FS §5.4 step 5 plus the override rules: an override that names nothing is a 404, an override
    /// onto a <c>readonly</c> partition is a 409 (FS §5.4), any other non-active state is a 503, and
    /// everything else — including every non-override case — is the 507 with the per-partition reasons.</summary>
    private static PspsException NoCandidates(PlacementResult result, long? size, string? overridePartition)
    {
        if (overridePartition is not null)
        {
            // The engine reports an unresolvable override as "no candidates AND nothing rejected": there was
            // no partition to judge in the first place.
            if (result.Rejected.Count == 0)
            {
                return new NotFoundException($"Partition '{overridePartition}' not found.");
            }

            var snapshot = result.Rejected[0].Partition;
            if (snapshot.State == PartitionState.ReadOnly)
            {
                return new PartitionReadOnlyException($"Partition '{snapshot.Name}' is read-only.");
            }

            if (snapshot.State != PartitionState.Active)
            {
                return new PartitionUnavailableException(snapshot.Name, $"Partition '{snapshot.Name}' is {StateText(snapshot.State)}.");
            }
        }

        return new InsufficientStorageException(NoCandidatesMessage(result, size))
        {
            Details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["rejected"] = RejectionDetails(result.Rejected) },
        };
    }

    private static string NoCandidatesMessage(PlacementResult result, long? size)
    {
        if (result.Rejected.Count == 0)
        {
            return "no active partitions";
        }

        // FS §15's worked example: "No partition can accept 5.2 GiB".
        return size is { } bytes
            ? $"No partition can accept {ByteSize.Format(bytes)}"
            : "No partition can accept the upload";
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

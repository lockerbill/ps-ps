using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary><c>rebalance</c> parameters (FS §9): the plan to apply, and nothing else. The moves themselves
/// live in the <c>rebalance_plans</c> row the operator looked at before pressing apply — copying them into
/// the job row would double the only copy that matters and let the two disagree.
///
/// <para>The name is lower-cased because <c>params_json</c> is rendered verbatim by the jobs API
/// (FS §16).</para></summary>
public sealed record RebalanceParams([property: JsonPropertyName("planId")] string PlanId);

/// <summary>How far through the plan the job is. <paramref name="MovesDone"/> is an INDEX into the plan's own
/// move list (DS §8.6 <c>moves_done</c>), so a resumed run picks up at the next move rather than replaying
/// transfers that already committed; <paramref name="Skipped"/> is how many of those were skipped, which is
/// what lets the final report name the number that moved without a counter of its own.</summary>
public sealed record RebalanceCheckpoint(int MovesDone, long BytesDone, int Skipped);

/// <summary>What a finished <c>rebalance</c> reports (<c>jobs.result_json</c>, DS §8.9).
/// <paramref name="Bytes"/> is what the copies actually streamed, not what the plan estimated.</summary>
public sealed record RebalanceResult(
    [property: JsonPropertyName("moved")] int Moved,
    [property: JsonPropertyName("skipped")] int Skipped,
    [property: JsonPropertyName("bytes")] long Bytes);

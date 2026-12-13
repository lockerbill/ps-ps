using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary><c>drain</c> parameters (FS §4.2, §9). A drain is about one partition and nothing else: the
/// targets are re-chosen per blob by the placement algorithm, so recording them here would only freeze a
/// decision that must stay current for the hours a drain can take.
///
/// <para>The name is lower-cased because <c>params_json</c> is rendered verbatim by the jobs API
/// (FS §16).</para></summary>
public sealed record DrainParams([property: JsonPropertyName("partitionId")] string PartitionId);

/// <summary>Where a drain has got to. <paramref name="LastBlobId"/> is the keyset cursor the next attempt
/// resumes the walk after — null at the start of a pass; <paramref name="SkippedThisPass"/> and
/// <paramref name="LastSkipReason"/> are what decides whether the pass that is ending earns another one or
/// ends the job (a pass that moved nothing and skipped something cannot do better by running again).</summary>
public sealed record DrainCheckpoint(
    string? LastBlobId,
    int Pass,
    long Done,
    long BytesDone,
    int SkippedThisPass,
    string? LastSkipReason);

/// <summary>What a finished <c>drain</c> reports (<c>jobs.result_json</c>, DS §8.9). <paramref name="Bytes"/>
/// is what the copies actually streamed, not what the index predicted.</summary>
public sealed record DrainResult(
    [property: JsonPropertyName("migrated")] long Migrated,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("passes")] int Passes);

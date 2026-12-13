using System.Text.Json.Serialization;

namespace Psps.Core.Services;

/// <summary><c>rescan</c> parameters (FS §4.4, §11). <paramref name="AdoptMissingAsDeleted"/> turns the
/// second phase from "flag the blob" into "and hide the file", which is the operator's way of saying "the
/// objects really are gone, stop listing files that cannot be read".</summary>
public sealed record RescanParams(string PartitionId, bool AdoptMissingAsDeleted);

/// <summary>What one rescan found, published as the job's <c>result</c> (FS §11, DS §8.9).
///
/// <para><paramref name="Skipped"/> is every object the walk met and could NOT account for: a name no
/// virtual path can hold, a trash slot with no readable sidecar, an index row too damaged to compare
/// against, or a single path whose reconciliation threw. It is deliberately a count of OBJECTS, not of
/// errors — the walk carries on past every one of them, because one unreadable path must not abandon a
/// sweep over a million good ones.</para></summary>
public sealed record RescanReport(
    [property: JsonPropertyName("imported")] long Imported,
    [property: JsonPropertyName("missing")] long Missing,
    [property: JsonPropertyName("mismatched")] long Mismatched,
    [property: JsonPropertyName("conflicts")] long Conflicts,
    [property: JsonPropertyName("staleTemporaries")] long StaleTemporaries,
    [property: JsonPropertyName("trashRebuilt")] long TrashRebuilt,
    [property: JsonPropertyName("skipped")] long Skipped,
    [property: JsonPropertyName("matched")] long Matched)
{
    /// <summary>A rescan that has not looked at anything yet.</summary>
    public static RescanReport Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0);
}

/// <summary>Where a rescan got to (DS §8.8). <paramref name="LastPath"/> is a DIAGNOSTIC, not a cursor:
/// <c>IStorageAdapter.ListAsync</c> has no resume point, so a rescan that is re-queued after a crash starts
/// the walk from the top and <paramref name="SoFar"/> starts again with it. Reconciling an object twice is
/// free — the second pass sees the first pass's import as a match — so restarting costs time and nothing
/// else.
///
/// <para><paramref name="StartedAt"/> is the one thing carried across: it is the instant "not seen by this
/// rescan" is measured against in phase 2, and it belongs to the RESCAN rather than to the attempt.</para></summary>
public sealed record RescanCheckpoint(DateTimeOffset StartedAt, string? LastPath, RescanReport SoFar);

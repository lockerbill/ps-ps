using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary>The <c>scrub</c> levels (FS §8.2). <see cref="Metadata"/> asks the provider what it holds;
/// <see cref="Full"/> reads the bytes back and re-hashes them.</summary>
public static class ScrubLevels
{
    public const string Metadata = "metadata";
    public const string Full = "full";

    public static bool IsValid(string? level) => level is Metadata or Full;
}

/// <summary><c>scrub</c> parameters (FS §8.2, §13). <paramref name="PartitionId"/> null is every partition;
/// <paramref name="SamplePercent"/> (0–100) applies to <see cref="ScrubLevels.Full"/> only — null checks
/// every blob, which is what an on-demand full scrub of one partition wants and what the weekly scheduled one
/// deliberately does not do.</summary>
public sealed record ScrubParams(string Level, string? PartitionId, double? SamplePercent);

/// <summary>Where a scrub got to, written after every blob. <paramref name="LastBlobId"/> is the keyset
/// cursor a resumed pass carries on from; the counts are carried with it so a resumed job reports the whole
/// sweep rather than the part after the crash.</summary>
public sealed record ScrubCheckpoint(
    string? LastBlobId,
    long Checked,
    long Ok,
    long Missing,
    long SizeMismatch,
    long HashMismatch,
    long Unverifiable,
    long Skipped);

/// <summary>What the scrub found, published as the job's <c>result</c> (DS §8.9).
/// <paramref name="Skipped"/> is every blob it did NOT verify: one on a partition that is switched off,
/// unreachable or being removed, one whose index row is too damaged to locate, and — for a sampled full
/// scrub — one this run's sample did not draw.</summary>
public sealed record ScrubResult(
    [property: JsonPropertyName("checked")] long Checked,
    [property: JsonPropertyName("ok")] long Ok,
    [property: JsonPropertyName("missing")] long Missing,
    [property: JsonPropertyName("sizeMismatch")] long SizeMismatch,
    [property: JsonPropertyName("hashMismatch")] long HashMismatch,
    [property: JsonPropertyName("unverifiable")] long Unverifiable,
    [property: JsonPropertyName("skipped")] long Skipped);

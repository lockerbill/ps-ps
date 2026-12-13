using System.Text.Json.Serialization;

namespace Psps.Core.Jobs.Handlers;

/// <summary><c>migrate</c> parameters (FS §9). It is the BLOB that migrates, so the blob id is what the job
/// is about; <paramref name="Path"/> is the path the caller named, carried for the operator reading
/// <c>GET /v1/jobs/{id}</c>, and <paramref name="Bytes"/> is the size measured at enqueue so
/// <c>progress.bytesTotal</c> is known before the first byte moves.
///
/// <para>The names are lower-cased because <c>params_json</c> is rendered verbatim by the jobs API (FS §16),
/// and the rest of the API is camelCase.</para></summary>
public sealed record MigrateParams(
    [property: JsonPropertyName("blobId")] string BlobId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("toPartitionId")] string ToPartitionId,
    [property: JsonPropertyName("bytes")] long Bytes);

/// <summary>A migration is a single item, so its checkpoint is a single bit: the transfer either has not been
/// committed yet or has. It exists for the crash window between the commit and the job's own terminal write —
/// a resumed run that finds it set knows the blob is already where it belongs and must not try again.</summary>
public sealed record MigrateCheckpoint(bool Done);

/// <summary>What a finished <c>migrate</c> reports (<c>jobs.result_json</c>, DS §8.9).</summary>
public sealed record MigrateResult(
    [property: JsonPropertyName("blobId")] string BlobId,
    [property: JsonPropertyName("bytes")] long Bytes,
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To);

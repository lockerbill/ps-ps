using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

/// <summary>DS §3.2 "uploads"/"upload_parts" repository. Every write saves immediately. Callers serialise
/// per-upload access via <c>UploadLocks</c> (Task 4) — <see cref="UpdateAsync"/> writes the whole row and has
/// no concurrent-counter hazard to guard against on its own.</summary>
public interface IUploadRepository
{
    Task<Upload?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Upload upload, CancellationToken ct);

    Task UpdateAsync(Upload upload, CancellationToken ct);

    /// <summary>Idempotent: a missing id is a no-op. Cascades <c>upload_parts</c> rows.</summary>
    Task DeleteAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<Upload>> ListByApiKeyAsync(string apiKeyId, CancellationToken ct);

    /// <summary>Every session, whoever started it. Only <c>GET /v1/uploads?all=true</c> (admin scope, FS §6.2)
    /// uses this; every other listing is scoped to one API key.</summary>
    Task<IReadOnlyList<Upload>> ListAllAsync(CancellationToken ct);

    /// <summary>Every session whose temp object lives on <paramref name="partitionId"/>. Removing a partition
    /// has to know about them: <c>uploads.partition_id</c> is a non-deferrable RESTRICT FK (DS §3.2), so a
    /// live session is a hard reason to refuse the removal (FS §4.2) or, with force, something to abort
    /// first.</summary>
    Task<IReadOnlyList<Upload>> ListByPartitionAsync(string partitionId, CancellationToken ct);

    /// <summary>Whether any session on <paramref name="partitionId"/> has its temp object under
    /// <paramref name="folderProviderPath"/>, at any depth: <c>temp_path</c> starts with the folder plus
    /// <c>/</c>, compared exactly (no <c>LIKE</c>, so <c>%</c> and <c>_</c> are plain characters and case
    /// matters). An expired row still counts until the cleanup job removes it. What the empty-folder delete
    /// asks before it removes a provider folder (ADR-0032).</summary>
    Task<bool> AnyOpenUnderAsync(string partitionId, string folderProviderPath, CancellationToken ct);

    /// <summary><c>expires_at &lt; now</c>.</summary>
    Task<IReadOnlyList<Upload>> ListExpiredAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>How many sessions have <c>expires_at &gt;= now</c> — the complement of
    /// <see cref="ListExpiredAsync"/>, counted in one query for the <c>psps_upload_sessions_active</c> gauge
    /// (DS §13).</summary>
    Task<int> CountActiveAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Ordered by <c>part_number</c> ascending.</summary>
    Task<IReadOnlyList<UploadPart>> GetPartsAsync(string uploadId, CancellationToken ct);

    Task UpsertPartAsync(UploadPart part, CancellationToken ct);

    /// <summary>Σ <c>size</c> where <c>status = 'buffered'</c>, across every upload.</summary>
    Task<long> SumBufferedBytesAsync(CancellationToken ct);

    Task<Upload?> GetByS3UploadIdAsync(string s3UploadId, CancellationToken ct);
}

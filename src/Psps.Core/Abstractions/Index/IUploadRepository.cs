using Psps.Core.Domain;

// A local name for the domain record: the sibling Psps.Core.Upload namespace (ChunkAligner, KeyedAsyncLock)
// is a member of the enclosing Psps.Core namespace, so an unqualified "Upload" here would resolve to THAT
// namespace rather than this type, even with a `using Upload = ...;` alias of the same name — enclosing-scope
// namespace members are checked before using directives. The alias changes nothing about the type itself
// (still Psps.Core.Domain.Upload everywhere else); it just gives this file a name that does not collide.
using UploadRow = Psps.Core.Domain.Upload;

namespace Psps.Core.Abstractions.Index;

/// <summary>DS §3.2 "uploads"/"upload_parts" repository. Every write saves immediately. Callers serialise
/// per-upload access via <c>UploadLocks</c> (Task 4) — <see cref="UpdateAsync"/> writes the whole row and has
/// no concurrent-counter hazard to guard against on its own.</summary>
public interface IUploadRepository
{
    Task<UploadRow?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(UploadRow upload, CancellationToken ct);

    Task UpdateAsync(UploadRow upload, CancellationToken ct);

    /// <summary>Idempotent: a missing id is a no-op. Cascades <c>upload_parts</c> rows.</summary>
    Task DeleteAsync(string id, CancellationToken ct);

    Task<IReadOnlyList<UploadRow>> ListByApiKeyAsync(string apiKeyId, CancellationToken ct);

    /// <summary>Every session, whoever started it. Only <c>GET /v1/uploads?all=true</c> (admin scope, FS §6.2)
    /// uses this; every other listing is scoped to one API key.</summary>
    Task<IReadOnlyList<UploadRow>> ListAllAsync(CancellationToken ct);

    /// <summary>Every session whose temp object lives on <paramref name="partitionId"/>. Removing a partition
    /// has to know about them: <c>uploads.partition_id</c> is a non-deferrable RESTRICT FK (DS §3.2), so a
    /// live session is a hard reason to refuse the removal (FS §4.2) or, with force, something to abort
    /// first.</summary>
    Task<IReadOnlyList<UploadRow>> ListByPartitionAsync(string partitionId, CancellationToken ct);

    /// <summary><c>expires_at &lt; now</c>.</summary>
    Task<IReadOnlyList<UploadRow>> ListExpiredAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>Ordered by <c>part_number</c> ascending.</summary>
    Task<IReadOnlyList<UploadPart>> GetPartsAsync(string uploadId, CancellationToken ct);

    Task UpsertPartAsync(UploadPart part, CancellationToken ct);

    /// <summary>Σ <c>size</c> where <c>status = 'buffered'</c>, across every upload.</summary>
    Task<long> SumBufferedBytesAsync(CancellationToken ct);

    Task<UploadRow?> GetByS3UploadIdAsync(string s3UploadId, CancellationToken ct);
}

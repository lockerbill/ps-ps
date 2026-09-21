using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;
using Psps.Core.Errors;

// A local name for the domain record: the sibling Psps.Core.Upload namespace (ChunkAligner,
// KeyedAsyncLock) is a member of the enclosing Psps.Core namespace, so an unqualified "Upload"
// here would resolve to THAT namespace, not this type — enclosing-scope namespace members are
// checked before using directives. The alias changes nothing about the type itself (still
// Psps.Core.Domain.Upload everywhere else); it just gives this file a name that does not collide.
using UploadRow = Psps.Core.Domain.Upload;

namespace Psps.Core.Tests.Fakes;

/// <summary>M3 additions: <see cref="IUploadRepository"/> plus <see cref="IReservationRepository.DeleteUploadOrphansAsync"/>.
/// Mirrors the real SQLite semantics: <c>upload_parts</c> rows are removed with their owning <c>uploads</c>
/// row (the real FK is <c>ON DELETE CASCADE</c>), and the S3 upload id unique constraint is enforced.</summary>
public sealed partial class InMemoryIndex
{
    private readonly Dictionary<string, UploadRow> _uploads = new(StringComparer.Ordinal);
    private readonly Dictionary<(string UploadId, int PartNumber), UploadPart> _uploadParts = new();

    public IReadOnlyDictionary<string, UploadRow> Uploads => _uploads;

    // ---------------------------------------------------------------- IReservationRepository (cont'd)

    Task<int> IReservationRepository.DeleteUploadOrphansAsync(CancellationToken ct)
    {
        var toRemove = _reservations.Values
            .Where(r => string.Equals(r.OwnerKind, "upload", StringComparison.Ordinal)
                        && (r.OwnerId is null || !_uploads.ContainsKey(r.OwnerId)))
            .Select(r => r.Id)
            .ToList();

        foreach (var id in toRemove)
        {
            _reservations.Remove(id);
        }

        return Task.FromResult(toRemove.Count);
    }

    // ---------------------------------------------------------------- IUploadRepository

    Task<UploadRow?> IUploadRepository.GetByIdAsync(string id, CancellationToken ct) =>
        Task.FromResult(_uploads.GetValueOrDefault(id));

    Task IUploadRepository.AddAsync(UploadRow upload, CancellationToken ct)
    {
        if (_uploads.ContainsKey(upload.Id))
        {
            throw new AlreadyExistsException($"Upload '{upload.Id}' already exists.");
        }

        CheckUploadS3IdUnique(upload);
        _uploads[upload.Id] = upload;
        return Task.CompletedTask;
    }

    Task IUploadRepository.UpdateAsync(UploadRow upload, CancellationToken ct)
    {
        CheckUploadS3IdUnique(upload);
        _uploads[upload.Id] = upload;
        return Task.CompletedTask;
    }

    Task IUploadRepository.DeleteAsync(string id, CancellationToken ct)
    {
        _uploads.Remove(id);

        var partKeys = _uploadParts.Keys.Where(k => string.Equals(k.UploadId, id, StringComparison.Ordinal)).ToList();
        foreach (var key in partKeys)
        {
            _uploadParts.Remove(key);
        }

        return Task.CompletedTask;
    }

    Task<IReadOnlyList<UploadRow>> IUploadRepository.ListByApiKeyAsync(string apiKeyId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UploadRow>>(
            [.. _uploads.Values.Where(u => string.Equals(u.ApiKeyId, apiKeyId, StringComparison.Ordinal))]);

    Task<IReadOnlyList<UploadRow>> IUploadRepository.ListAllAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UploadRow>>([.. _uploads.Values]);

    Task<IReadOnlyList<UploadRow>> IUploadRepository.ListByPartitionAsync(string partitionId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UploadRow>>(
            [.. _uploads.Values.Where(u => string.Equals(u.PartitionId, partitionId, StringComparison.Ordinal))]);

    Task<IReadOnlyList<UploadRow>> IUploadRepository.ListExpiredAsync(DateTimeOffset now, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UploadRow>>([.. _uploads.Values.Where(u => u.ExpiresAt < now)]);

    Task<IReadOnlyList<UploadPart>> IUploadRepository.GetPartsAsync(string uploadId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<UploadPart>>(
            [.. _uploadParts.Values
                .Where(p => string.Equals(p.UploadId, uploadId, StringComparison.Ordinal))
                .OrderBy(p => p.PartNumber)]);

    Task IUploadRepository.UpsertPartAsync(UploadPart part, CancellationToken ct)
    {
        _uploadParts[(part.UploadId, part.PartNumber)] = part;
        return Task.CompletedTask;
    }

    Task<long> IUploadRepository.SumBufferedBytesAsync(CancellationToken ct) =>
        Task.FromResult(_uploadParts.Values
            .Where(p => string.Equals(p.Status, "buffered", StringComparison.Ordinal))
            .Sum(p => p.Size));

    Task<UploadRow?> IUploadRepository.GetByS3UploadIdAsync(string s3UploadId, CancellationToken ct) =>
        Task.FromResult(_uploads.Values.FirstOrDefault(u => string.Equals(u.S3UploadId, s3UploadId, StringComparison.Ordinal)));

    private void CheckUploadS3IdUnique(UploadRow upload)
    {
        if (upload.S3UploadId is null)
        {
            return;
        }

        if (_uploads.Values.Any(u => !string.Equals(u.Id, upload.Id, StringComparison.Ordinal)
                                      && string.Equals(u.S3UploadId, upload.S3UploadId, StringComparison.Ordinal)))
        {
            throw new AlreadyExistsException($"s3_upload_id '{upload.S3UploadId}' already exists.");
        }
    }
}

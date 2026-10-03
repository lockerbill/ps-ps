using Microsoft.EntityFrameworkCore;
using Psps.Core.Abstractions.Index;
using Psps.Core.Domain;

namespace Psps.Index.Repositories;

internal sealed class UploadRepository(PspsDbContext db) : IUploadRepository
{
    public async Task<Upload?> GetByIdAsync(string id, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);

    public async Task AddAsync(Upload upload, CancellationToken ct)
    {
        db.Uploads.Add(upload);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task UpdateAsync(Upload upload, CancellationToken ct)
    {
        db.Uploads.Update(upload);
        await db.SaveChangesMappingUniqueViolationAsync(ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var upload = await db.Uploads.FirstOrDefaultAsync(u => u.Id == id, ct).ConfigureAwait(false);
        if (upload is null)
        {
            return;
        }

        db.Uploads.Remove(upload);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Upload>> ListByApiKeyAsync(string apiKeyId, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().Where(u => u.ApiKeyId == apiKeyId).ToListAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Upload>> ListAllAsync(CancellationToken ct) =>
        await db.Uploads.AsNoTracking().ToListAsync(ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<Upload>> ListByPartitionAsync(string partitionId, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().Where(u => u.PartitionId == partitionId).ToListAsync(ct).ConfigureAwait(false);

    /// <summary>An exact <c>substr</c> prefix match rather than <c>LIKE</c>/<c>StartsWith</c> (case-insensitive
    /// for ASCII in SQLite, and <c>%</c>/<c>_</c> would be wildcards), as <c>NodeRepository</c>'s subtree query
    /// does. The length is SQLite's own <c>length()</c>, in characters, never C#'s UTF-16 count: a name outside
    /// the BMP is one character to <c>substr</c> but two code units to <see cref="string.Length"/>.
    /// <c>partition_id</c> is indexed, so this reads one partition's handful of sessions.</summary>
    public async Task<bool> AnyOpenUnderAsync(string partitionId, string folderProviderPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(folderProviderPath);

        var prefix = folderProviderPath + "/";

        return await db.Uploads
            .FromSqlInterpolated($"SELECT * FROM uploads WHERE partition_id = {partitionId} AND substr(temp_path, 1, length({prefix})) = {prefix}")
            .AsNoTracking()
            .AnyAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Upload>> ListExpiredAsync(DateTimeOffset now, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().Where(u => u.ExpiresAt < now).ToListAsync(ct).ConfigureAwait(false);

    public async Task<int> CountActiveAsync(DateTimeOffset now, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().CountAsync(u => u.ExpiresAt >= now, ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<UploadPart>> GetPartsAsync(string uploadId, CancellationToken ct) =>
        await db.UploadParts.AsNoTracking()
            .Where(p => p.UploadId == uploadId)
            .OrderBy(p => p.PartNumber)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    public async Task UpsertPartAsync(UploadPart part, CancellationToken ct)
    {
        var existing = await db.UploadParts
            .FirstOrDefaultAsync(p => p.UploadId == part.UploadId && p.PartNumber == part.PartNumber, ct)
            .ConfigureAwait(false);

        if (existing is null)
        {
            db.UploadParts.Add(part);
        }
        else
        {
            existing.Size = part.Size;
            existing.Md5 = part.Md5;
            existing.Status = part.Status;
            existing.BufferFile = part.BufferFile;
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    public async Task<long> SumBufferedBytesAsync(CancellationToken ct) =>
        await db.UploadParts.AsNoTracking()
            .Where(p => p.Status == "buffered")
            .SumAsync(p => (long?)p.Size, ct)
            .ConfigureAwait(false) ?? 0L;

    public async Task<Upload?> GetByS3UploadIdAsync(string s3UploadId, CancellationToken ct) =>
        await db.Uploads.AsNoTracking().FirstOrDefaultAsync(u => u.S3UploadId == s3UploadId, ct).ConfigureAwait(false);
}

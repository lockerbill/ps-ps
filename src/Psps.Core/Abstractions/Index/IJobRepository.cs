using Psps.Core.Domain;

namespace Psps.Core.Abstractions.Index;

public interface IJobRepository
{
    Task<Job?> GetByIdAsync(string id, CancellationToken ct);

    Task AddAsync(Job job, CancellationToken ct);

    Task UpdateAsync(Job job, CancellationToken ct);

    /// <summary>Newest first, ordered by <c>created_at</c> then <c>id</c> descending. Cursor is
    /// base64url(id) of the last item on the previous page.</summary>
    Task<Page<Job>> ListAsync(string? status, string? kind, string? cursor, int limit, CancellationToken ct);
}

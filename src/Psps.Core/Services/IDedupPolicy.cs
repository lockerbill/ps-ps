using Psps.Core.Domain;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>DS §6.1 step 9 / §8.3, as seen by <see cref="UploadCommitter"/>: given the hash of content that
/// is already on a provider under a temp name, is there an existing blob we can point a new node at instead
/// of keeping the new copy? Implemented by <c>NoDedupPolicy</c> until <c>BlobService</c> lands (M3 task 5).</summary>
public interface IDedupPolicy
{
    /// <summary>A live blob with the same <c>(sha256, size)</c> on an <c>active</c> or <c>readonly</c>
    /// partition, or null when there is none.</summary>
    Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct);

    /// <summary>Creates a node at <paramref name="path"/> referencing <paramref name="blob"/>
    /// (<c>is_canonical = false</c>) and increments the blob's reference count.</summary>
    Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct);
}

/// <summary>The default: dedup is never applied, so every upload keeps its own copy (M1/M2 behaviour). M3
/// task 5 replaces this registration with <c>BlobService</c>.</summary>
public sealed class NoDedupPolicy : IDedupPolicy
{
    public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
        Task.FromResult<Blob?>(null);

    public Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct) =>
        throw new NotSupportedException("Dedup is not enabled; FindReusableAsync never returns a blob.");
}

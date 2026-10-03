using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>DS §6.1 step 9 / §8.3, as seen by <see cref="UploadCommitter"/>: given the hash of content that
/// is already on a provider under a temp name, is there an existing blob we can point a new node at instead
/// of keeping the new copy? <see cref="BlobService"/> answers yes when <c>dedup.mode</c> is
/// <c>reference</c>; <see cref="NoDedupPolicy"/> always answers no.
///
/// <para>Only the reuse DECISION is behind this seam. Removing a reference
/// (<see cref="BlobService.RemoveReferenceAsync"/>) is not: references created while dedup was on still have
/// to be honoured after it is switched off, so delete/overwrite always go straight to
/// <see cref="BlobService"/>.</para></summary>
public interface IDedupPolicy
{
    /// <summary>A live blob with the same <c>(sha256, size)</c> on an <c>active</c> or <c>readonly</c>
    /// partition, or null when there is none.</summary>
    Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct);

    /// <summary>Creates a node at <paramref name="path"/> referencing <paramref name="blob"/>
    /// (<c>is_canonical = false</c>) and increments the blob's reference count — or, when the blob's holder
    /// was trashed after the caller found it, makes the new node the holder (see
    /// <see cref="BlobService.AddReferenceAsync"/>).</summary>
    Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct);
}

/// <summary><c>dedup.mode: off</c>: dedup is never applied, so every upload keeps its own copy.</summary>
public sealed class NoDedupPolicy : IDedupPolicy
{
    public static NoDedupPolicy Instance { get; } = new();

    public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
        Task.FromResult<Blob?>(null);

    public Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct) =>
        throw new NotSupportedException("Dedup is not enabled; FindReusableAsync never returns a blob.");
}

/// <summary>Picks the policy per call from <c>dedup.mode</c> (FS §18): the setting is runtime-tunable through
/// <c>PATCH /v1/config</c>, so binding it once at container build time would make a change need a restart.
/// Everything else about dedup lives in <see cref="BlobService"/>; this only decides whether to ask it.</summary>
public sealed class DedupPolicySelector(IPspsSettings settings, BlobService blobService) : IDedupPolicy
{
    public const string ReferenceMode = "reference";

    public Task<Blob?> FindReusableAsync(string sha256, long size, CancellationToken ct) =>
        Active.FindReusableAsync(sha256, size, ct);

    public Task<Node> AddReferenceAsync(Blob blob, VirtualPath path, NodeMeta meta, CancellationToken ct) =>
        Active.AddReferenceAsync(blob, path, meta, ct);

    private IDedupPolicy Active =>
        string.Equals(settings.Current.Dedup.Mode, ReferenceMode, StringComparison.OrdinalIgnoreCase)
            ? blobService
            : NoDedupPolicy.Instance;
}

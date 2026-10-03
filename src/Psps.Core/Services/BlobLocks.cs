using Psps.Core.Uploads;

namespace Psps.Core.Services;

/// <summary>Per-blob mutual exclusion for the operations that decide who holds a shared blob's object
/// (DS §8.3): trashing a node (<see cref="TrashService.TrashFileAsync"/>), dropping a reference for good
/// (<see cref="BlobService.RemoveReferenceAsync"/>), restoring a trashed node
/// (<see cref="TrashService.RestoreAsync"/>) and adding a dedup reference
/// (<see cref="BlobService.AddReferenceAsync"/>). Each reads the blob's nodes, picks a holder, moves the
/// object and commits; two of them on the same blob at once — the canonical holder and a reference deleted
/// together — would each act on what the other was about to change, and the promotion could write a
/// reference it had read as live back over that reference's own trash. Under this lock each re-reads its node
/// and the blob first, so the second one decides from what the first one committed. A migration's
/// compare-and-swap commit (<see cref="BlobMigrator"/>) takes it too — only for its transaction, not for the
/// transfer — so it never re-reads the row between another operation's provider move and that one's commit.
/// So does a single-file move or rename (<see cref="NamespaceService"/>), which decides no holder but moves the
/// object and rewrites the row's <c>provider_ref</c>: under the lock it acts on where the object is now and
/// cannot write back over a migration's commit.
///
/// <para>A singleton: the lock must be process-wide, not per request scope (ps-ps is one
/// process). Keyed by blob id and reference counted, so a long-running server does not keep one semaphore per
/// blob it ever touched.</para></summary>
public sealed class BlobLocks
{
    private readonly KeyedAsyncLock _locks = new();

    /// <summary>Waits for exclusive access to <paramref name="blobId"/>'s holder decisions. Dispose the
    /// result to release it. Not re-entrant: a holder of one blob's lock must never ask for it again.</summary>
    public ValueTask<IDisposable> AcquireAsync(string blobId, CancellationToken ct) => _locks.AcquireAsync(blobId, ct);
}

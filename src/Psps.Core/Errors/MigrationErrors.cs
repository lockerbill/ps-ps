namespace Psps.Core.Errors;

/// <summary>The blob row changed between the copy and the commit of a migration (DS §8.6's compare-and-swap):
/// another actor re-homed it, moved it, or migrated it first, so the object this migration just wrote to the
/// target describes a blob that no longer exists in that shape. The migration abandons its own work and the
/// index is left exactly as the other actor left it.
///
/// <para>A drain or a rebalance treats this as "skip and move on" — the blob is somebody else's business now.
/// A single <c>migrate</c> job is a user request, so it FAILS with this message instead: "superseded" is a
/// real answer, not a reason to retry.</para></summary>
public sealed class MigrationSupersededException(string blobId)
    : PspsException("Conflict", $"blob {blobId} changed while it was being migrated");

/// <summary>Content read off a provider did not hash to what the index records (DS §8.6): the bytes that
/// arrived at the target are not the blob's. The target copy is deleted, the blob is marked
/// <c>hash-mismatch</c> for the scrub to report, and the SOURCE is never touched — a migration that cannot
/// prove it copied the right bytes must not delete the only copy there is.</summary>
public sealed class IntegrityException(string blobId, string detail)
    : PspsException("ChecksumMismatch", $"blob {blobId}: {detail}");

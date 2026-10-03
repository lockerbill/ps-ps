# ADR-0031: The case guard covers restore and migration; a provider lock is retryable

Date: 2026-10-03 · Status: Accepted (M12)

## Context

ADR-0025 put a Core case guard in front of a move, a copy, a folder move and a folder copy. The v1 final
review left five gaps around it:

- **Two more writes put a name on a partition through the index and skipped the guard.** A trash restore
  lands the restored node on its blob's partition, either as the object's new home or as a reference. A
  migration (`migrate`, `drain`, `rebalance`) lands a live holder's object on its mirrored path on the target.
  Either could put `report.txt` beside an existing `Report.txt` on a case-insensitive provider.
- **The guard walked the target once per partition.** A folder move whose files live on three partitions
  listed every target level three times.
- **The copy guard's comment gave the wrong reason** for refusing a reference copy ("a copy keeps its
  source"). A reference copy writes nothing on the provider now.
- **A provider lock answered `retryable: false`.** OneDrive's `423 Locked` (a checked-out item) maps to a
  `StorageConflictException`, like a name conflict, but it clears on its own.
- **Drive's stat took the oldest of ALL by-name matches**, so a stat of `Report.txt` could report an older
  `report.txt` even when `Report.txt` exists. Folder resolution already preferred an exact spelling.

## Decision

1. **One `CaseGuard`, used by `NamespaceService`, `TrashService` and `BlobMigrator`.** It first drops the
   partitions whose adapter sets `CaseSensitive` and returns at once when none is left. It then walks the
   target's segments ONCE for all remaining partitions: each level's children are listed once, and each
   case-variant child's partition set (its blob's partition for a file, `ListPartitionIdsUnderAsync` for a
   folder) is computed once and intersected with the filtered set. ADR-0025's semantics for move, copy and
   folder move are unchanged. An adapter that cannot be built still counts as case-insensitive, now logged at
   Warning naming the partition instead of at Debug.
2. **A restore is guarded** on the blob's partition, after the job-lock and reachability checks and before the
   overwrite trashes anything. A refused restore with `overwrite` trashes nothing.
3. **A migration of a live holder is guarded** on the target, excluding the holder, after the job-lock check
   and before the reservation, so nothing is reserved or copied. A trashed holder is not guarded: its trash
   slot (`.psps-trash/<nodeId>/…`) is a name unique to that node.
4. **A migration conflict is a per-blob skip.** `ConflictException` joins `DrainJob`'s and `RebalanceJob`'s
   skippable lists: that one blob cannot go to that target, and the rest of the partition or plan is fine.
   The drain tries only its first-choice target (the placement algorithm's first candidate), so a case
   conflict there fails the pass even when another partition, a case-sensitive one or one without the
   sibling, could hold the blob; a requeue makes the same choice again. No next-candidate fallback is added.
   The drain names the blob in the job's `error` when its pass fails; the operator resolves it (a rename, or
   a placement rule or `psps migrate --to` that sends it to another partition) and requeues. The rebalance
   counts it in `skipped` and logs the blob id at Warning.
5. **The reference-copy rationale, corrected.** A reference copy writes nothing on the provider now, but when
   the canonical holder goes, `BlobService.PromoteAsync` moves the object onto the reference's path on the
   blob's partition. So the reference's path must be placeable there, and the copy is still guarded.
6. **The guard compares node names, and a dedup reference counts as occupying its own path** on its blob's
   partition, although its object sits at the holder's path (point 5 is why). Both choices err toward a
   refusal, never toward a silent merge.
7. **Rescan gets no guard.** Whatever it imports already coexists on the provider under those names, so it
   cannot create a collision there.
8. **A provider lock is retryable.** `StorageConflictException` still answers `409 Conflict` on REST and
   `409 OperationAborted` on S3, with `retryable: true` when `providerStatus` is `423` and `false` otherwise.
9. **Drive's stat prefers the exact spelling.** `FolderIdCache.FindChildAsync` takes the oldest match spelled
   exactly as asked (ordinal, NFC), else the oldest of all; the caller still reports the provider's own
   spelling, which is what lets the upload guard see a case difference.

The OneDrive and Dropbox `EnsureFolderAsync` loops now share one shape and take the level's requested path
from `ProviderPath.Prefix(n)`; behaviour is unchanged.

## Consequences and the cost if this is wrong

- A restore or migration that would collide is a clean `409` (or a named skip) instead of a provider-side
  merge or a `502` from the adapters' backstop.
- A drain can now leave case-colliding blobs behind on a draining partition. The job fails its last pass,
  naming the blob in its `error`, and the partition is not marked drained; the operator renames or removes
  one of the two names, or sends the blob elsewhere (a placement rule, `psps migrate --to`), and requeues
  the job. Because the drain only tries its first-choice target, this can happen even when another
  partition could have taken the blob without any conflict. That is the cost if this is wrong: a manual step
  where a merge on the provider would have been silent, sometimes where a different target would have
  needed none.
- The guard is still index-only (ADR-0025 point 4). What the index does not know is left to the adapters'
  own refusal.
- Counting a reference as occupying its path can refuse a write that would never have collided, if the
  reference is purged before its holder. That refusal is visible and easy to work around; a merge is neither.
- A client that retries on `retryable: true` may retry a `423` a few times before the lock clears. A name
  conflict still says `false`, so no client loops on one.

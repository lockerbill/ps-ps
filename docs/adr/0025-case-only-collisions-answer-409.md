# ADR-0025: Case-only collisions answer `409` from Core, before any provider call

Date: 2026-09-26 · Status: Accepted (M11) · Amended by ADR-0031 (M12)

## Context

ps-ps' own tree is case-sensitive: `/docs/report.txt` and `/docs/Report.txt` are two nodes. Drive, OneDrive
and Dropbox match names case-insensitively, and so does LocalFs on a case-insensitive host. None of those
adapters sets `AdapterCapabilities.CaseSensitive`; only S3 and a case-sensitive LocalFs do. On such a
partition two ps-ps names that differ only by letter case are one provider name.

M10 closed the destructive half of this: every OAuth adapter's destination clearing now compares the
occupant's own spelling with the destination's and refuses a case-only occupant with a
`StorageConflictException`, deleting nothing (IMPLEMENTATION_PLAN, M10 record, "a provider delete outside FS
§7"). Four gaps were left and carried into M11:

- Core's index checks are ordinal, so a move, copy or folder move onto a case sibling went all the way to
  the provider, and the adapter's refusal reached the client as a `502 ProviderError`. That is wrong both
  ways: it is the client's conflict to resolve, and a 502 says the server is broken.
- `EnsureFolderAsync` treated `nameAlreadyExists` (OneDrive), `path/conflict/folder` (Dropbox) and a by-name
  match (Drive) as success, whatever the existing folder was called. Uploading `/vol/Docs/new.txt` beside an
  existing `/vol/docs` put the file into `docs`, silently merging two of ps-ps' folders on the provider.
- `UploadPreparer`'s M10 guard stat'ed the leaf only, so the same upload was not caught there either.
- Drive's `CopyAsync` cleared the destination name with no exception for the source, so a copy onto its own
  exact name deleted the file being copied. No Core caller reaches it (Core copies to a temporary name and
  then moves), but the adapter contract should not depend on that.

## Decision

1. **A Core case guard in `NamespaceService`**, run for a move, a copy, a folder move and a folder copy
   after the ordinary path checks and before anything is created, trashed or asked of a provider. For each
   partition the operation will write on (a file's blob partition; for a folder, every partition a live file
   under it lives on) whose adapter does not set `CaseSensitive`, it walks every segment of the target from
   the volume down and looks through the index's live children of each parent. A child whose name equals
   the segment after NFC under `OrdinalIgnoreCase` but not ordinally is a conflict when it has content on
   that same partition (a file whose blob is there, or a folder with a live file there). The answer is
   `ConflictException` → `409 Conflict`.
2. **The node being moved never counts.** `/x/a.txt` → `/x/A.txt` is a rename of the object itself and stays
   allowed. A copy excludes nothing: it keeps its source, so the source spelled differently would share one
   provider name with the copy.
2a. **A case-only rename of a FOLDER is refused when it has content on a case-insensitive partition.**
   `/vol/a` → `/vol/A` (same parent, names equal after NFC under `OrdinalIgnoreCase`) answers `409 Conflict`
   before anything changes when any file in the subtree lives on a partition whose adapter does not set
   `CaseSensitive`. The reason: the adapter contract has no folder move. A folder move moves its files one by
   one, and a case-insensitive provider resolves `vol/A` to the existing `vol/a`, so the provider folder would
   keep its old spelling while the index says `/vol/A`. Every later upload into it would then be refused by
   the segment guard (point 6), and on Drive the job itself would stop on point 7's refusal after the index
   subtree had already been rewritten. An empty folder, or one whose content lives only on case-sensitive
   partitions, may be renamed. A user who wants the new spelling renames through a temporary name
   (`/vol/a` → `/vol/tmp` → `/vol/A`); each step is an ordinary move.
3. **A sibling on a different partition is not a conflict.** It lives in a different provider namespace.
4. **The index is the only input.** There is no adapter `StatAsync` fallback. What the index does not know (an
   object put on the provider behind ps-ps' back) is caught by the adapters' own refusal, which is the
   backstop.
5. **The backstop answers `409` too.** `StorageConflictException` maps to `409 Conflict` on REST (with
   `provider`, `providerStatus`, `retryable: false`) and `409 OperationAborted` on S3, logged at Warning. S3
   has no plain `Conflict` code; `OperationAborted` is its 409 for a conflicting operation and does not claim
   a bucket is involved, as `BucketNotEmpty` or `BucketAlreadyExists` would.
6. **Uploads compare every segment against the provider's spelling.** `UploadPreparer` stats each segment
   below the partition root, from the volume down, and stops at the first one the provider does not hold.
   A segment the provider spells differently (ordinal, NFC) is a `409`, before any folder is created.
7. **`EnsureFolderAsync` accepts an existing folder only under exactly the requested spelling.** OneDrive
   and Dropbox stat the level after a "name already exists" answer and compare its name ordinally after NFC.
   Drive prefers an exact spelling among its by-name matches and refuses when there are only case variants.
   A case-only match is a `StorageConflictException` and nothing below it is created. The partition root's
   own segments are the operator's configuration and are not judged.
8. **Drive's `CopyAsync` refuses a destination held by its own source** with a `StorageConflictException`,
   before any delete, as OneDrive and Dropbox already did.
9. **One NFC helper.** `Psps.Core.Paths.Nfc.Of` replaces the three private copies in the OAuth adapters
   (ADR-0015), so the comparison the guard and the adapters make cannot drift.

## Consequences and the cost if this is wrong

- A case-only collision is a clean `409` on every surface, instead of a `502` after a provider round trip. A
  refused move, copy or folder move changes nothing. `/x/a.txt` → `/x/A.txt` still works; `/vol/a` →
  `/vol/A` with content on a case-insensitive partition does not (point 2a) and needs two moves.
- A plain folder creation (`mkdir`) is index-only and is not checked: an empty folder lives on no partition,
  so there is nothing on any provider for it to collide with. "Folder creation" in FS §15 means the
  provider-side folder creation performed during a write (`EnsureFolderAsync`), which point 7 covers.
- The move/copy guard reads the parent's children once per target segment, through `ListChildrenAsync` in
  pages of 5000. A move into a folder with very many children costs that listing. Moves are rare next to
  uploads, and uploads do not pay it: they stat the provider instead, which is O(depth) calls, and on a
  case-insensitive LocalFs host each stat is an enumeration of the parent directory (already true of M10's
  leaf-only guard).
- An adapter that cannot be built when the guard runs counts as case-insensitive, the safe default LocalFs'
  own probe uses. The guard is index-only, so the worst case is a refusal a case-sensitive provider would
  not have needed, while the partition is unreachable anyway.
- The guard only knows what the index knows. A folder that exists on the provider but holds no file ps-ps
  indexed does not count as occupying the partition, so a move into its case variant reaches the provider,
  where `EnsureFolderAsync` or the destination clearing refuses it. That answer is the backstop's `409`, not
  a silent merge.
- An upload refused this way has already created its parent folder rows in the index (the order
  `UploadService` has always had), so an empty `/vol/Docs` row can be left beside `/vol/docs`: a refused
  upload changes nothing on any provider, but it is not "nothing at all", and FS §15 says so. The row holds
  no content and occupies no partition, and any later write under it meets the same guard.
- Whether Drive's `files.list q="name = '…'"` matches case-insensitively is still a live-account question
  (DS §7.3). If it matches exactly, the Drive half of point 7 never fires and costs nothing.

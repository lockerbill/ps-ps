# ADR-0018: The S3 adapter represents a folder with an empty marker object

Date: 2026-09-07 · Status: Accepted (M4)

## Context

S3 has no folders. DS §5.2 therefore said the S3 adapter's `EnsureFolderAsync` is a no-op and that `ListAsync(recursive: false)` synthesises folders from `CommonPrefixes` — a folder exists exactly as long as some object's key lies under it.

The adapter contract suite (DS §14) says otherwise, in two facts every provider has to satisfy:

- `EnsureFolderAsync_is_idempotent_under_concurrency` calls `EnsureFolderAsync(f)` sixteen times and then requires `StatAsync(f)` to report a folder.
- `List_non_recursive_returns_sorted_folders_and_files` creates two empty folders and requires both to appear in the listing.

With a pure no-op, neither can hold: nothing was created, so nothing can be found. The behaviour Core relies on is not "S3 has folders" but "a folder the user made stays made" — ps-ps mirrors a virtual tree onto the provider (ADR-0002), and a user's empty folder is part of that tree. Without a provider-side trace, an empty folder would also vanish from a rescan (M8) even though the index still lists it.

The S3 convention for this is an empty object whose key ends in `/` — what the AWS and MinIO consoles create for "new folder" and display as one.

## Decision

`EnsureFolderAsync(f)` writes the zero-byte object `<root>/<f>/`. `DeleteFolderIfEmptyAsync(f)` deletes that marker when nothing else lives under the prefix, and does nothing otherwise. The partition root gets no marker: `StatAsync(ProviderPath.Root)` answers "folder" unconditionally.

Listings hide markers as entries and keep them as folders: a non-recursive listing skips the prefix's own marker (its `CommonPrefixes` already names the child folders), and a recursive one turns a marker key into a folder entry rather than a zero-byte file.

DS §5.2 and §7.2 are updated to say this, and FS §7's list of code paths allowed to delete a provider object gains the marker deletion.

## Consequences

- Empty folders survive on S3 exactly as they do on LocalFs, and the contract suite stays capability-free: every provider satisfies every fact.
- One extra `PutObject` per folder creation and one `ListObjectsV2` (plus at most one `DeleteObject`) per empty-folder cleanup. Folder creation is rare compared with uploads.
- One more provider-delete path, which FS §7 now names. It only ever deletes a zero-byte marker, never data: the delete is guarded by a listing that proves the prefix holds nothing else.
- A bucket written by another tool without markers still lists correctly — a folder is a folder because keys live under it, marker or not.
- The marker is invisible to Core: it never appears as a file entry, and `StatAsync` of the folder reports `IsFolder = true` with size 0.

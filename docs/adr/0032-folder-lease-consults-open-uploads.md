# ADR-0032: The empty-folder delete consults open uploads

Date: 2026-10-03 · Status: Accepted (M12) · Amends ADR-0024

## Context

ADR-0024 put a folder lease in `LeasedAdapter`. Writers share a folder; the empty-folder delete takes it
for itself. It left one gap, recorded as a residual: **the lease covers a session object, not an upload.**

A REST resumable upload and an S3 multipart upload span many requests. Each request resumes the provider
session, writes one part and disposes the session. Between two requests nothing holds the folder. On
Drive, OneDrive and Dropbox the upload's temporary object does not exist until completion: the session
lives at the provider, not in the folder. So if the last other file in the folder is deleted or moved in
that gap, `NamespaceService` offers the folder, the adapter lists it as empty, and the recursive delete
removes it from under the open upload. What the next part or the completion then meets is
provider-specific.

The v1 final review carried this into M12.

## Decision

1. **The delete asks the `uploads` table.** `LeasedAdapter.DeleteFolderIfEmptyAsync`, once it holds the
   folder's exclusive lease and before it calls the adapter, asks a new optional Core abstraction:
   `IOpenUploads.AnyUnderAsync(partitionId, folder)`. "Yes" returns like "not empty" and logs at Debug.
   The host's implementation (`ScopedOpenUploads`) opens a DI scope per call and runs
   `IUploadRepository.AnyOpenUnderAsync`. `AdapterRegistry` takes it as an optional constructor
   parameter and passes it, with the partition id, to every `LeasedAdapter` it builds.
2. **It matches on `temp_path`.** An upload's temporary object is created next to its target:
   `UploadPreparer` names it `<target's parent>/.psps-upload-<ulid>-<name>`, in the very folder the upload
   completes into. So "a row's `temp_path` is under this folder" is the same as "an upload is completing
   into this folder or below it". The query is `partition_id = @p AND substr(temp_path, 1, length(@prefix))
   = @prefix` with `@prefix = folder + "/"`. No `LIKE`: `%` and `_` in a name are plain characters, and
   case matters, as it does for the lease keys. `partition_id` is indexed. Every row counts, expired or
   not, until the cleanup job removes it.
3. **The probe runs under the exclusive lease.** While it is held, no begin or resume can take a shared
   lease on the folder, so no upload can start between the probe's "no" and the delete.
4. **A begin writes its row before it lets the session go.** `UploadSessionService.BeginAsync` now
   inserts the `uploads` row first and disposes the session it began second. The session's shared lease
   keeps the delete out until the row exists, and the probe sees the row from then on. Disposing first
   would leave a moment where neither covers the folder.
5. **An adapter with `AtomicEmptyFolderDelete` is never asked.** S3's delete cannot take content with it
   (ADR-0024 decision 6), so it pays no query.
6. **A failing probe leaves the folder.** The exception propagates to the caller, and both callers
   (`NamespaceService`, `BlobService`) are best effort and log it at Warning. A folder left behind is
   untidy; a folder removed under an upload is not.

## Consequences and the cost if this is wrong

- **One indexed query per empty-folder delete** on LocalFs, Drive, OneDrive and Dropbox. It reads one
  partition's handful of sessions. Deletes are rare next to reads and writes.
- **A folder whose upload was abandoned stays** until the cleanup job expires the row and a later delete
  offers the folder again. Nothing sweeps it in between. The same is true today of a delete that timed out.
- **Any depth counts.** The query matches below the folder at any depth, so a delete offered `a` also
  leaves it while an upload into `a/b/c` is open, as the lease already does for a writer in flight.
- `IOpenUploads` is optional. A registry built without one (unit tests, tools) behaves exactly as ADR-0024
  did.
- If this is wrong and the probe is removed, the between-request gap returns exactly as ADR-0024 described
  it. No stored data depends on it.

## Tests

`LeasedAdapterFolderLeaseTests` (a "yes" never reaches the adapter; a "no" proceeds; an atomic adapter is
never asked), `UploadRepositoryTests.AnyOpenUnderAsync_matches_only_temp_paths_under_the_folder`, and the
server-level `FolderGapTests`, which fails without this change: a resumable upload into `/vol/new` loses its
folder between parts when the only other file in it is trashed. Its partition is LocalFs underneath with the
OAuth providers' empty-folder delete on top (blind to an in-progress temporary object, then recursive),
because real LocalFs keeps its temporary file in the folder from the first byte and cannot show the gap.

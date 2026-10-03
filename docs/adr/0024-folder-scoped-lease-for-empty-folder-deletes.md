# ADR-0024: A folder-scoped lease closes the empty-folder delete race

Date: 2026-09-27 · Status: Accepted (M11; decision 6 added by the M11 final-review fix wave) · Amended by ADR-0032 (M12)

## Context

`IStorageAdapter.DeleteFolderIfEmptyAsync` removes a provider folder only when nothing lives in it. S3 and
LocalFs can do that atomically: S3 deletes one marker object and leaves the rest of the prefix alone
(ADR-0018), and LocalFs' directory delete refuses a directory that is not empty. Drive, OneDrive and Dropbox
cannot. None of them has a "delete if empty" call, and their folder delete is **recursive**. So the three
adapters do two calls: list the folder with a page size of one, then delete it if the listing came back
empty (DS §7.3–7.5).

Anything that lands in the folder between those two calls is deleted with it. That is a provider delete of
live content, and it is on nobody's FS §7 list. Two Core callers reach it, both best effort by contract:

- `NamespaceService.DeleteFolderIfEmptyBestEffortAsync`, after a file delete or move empties its parent, and
  at the end of a folder move or folder delete job.
- `BlobService.DeleteEmptySlotBestEffortAsync`, after a purge or restore empties a `.psps-trash/<nodeId>/` slot.

Meanwhile an upload, a move, a copy or a trash move can be writing into the same folder. The race has been
there since M7. M10's final review carried it into M11.

## Decision

1. **The lease lives in `LeasedAdapter`**, the wrapper `AdapterRegistry` already hands out for every
   partition (DS §5). It is a map from provider path to lease state (`FolderLeases`), one per adapter
   instance, in memory, under one lock. Keys are `ProviderPath.Value` compared ordinally. The partition
   root is never a key, because no adapter deletes it.
2. **Writers share.** Every call that can create something inside a folder takes a shared lease on that
   folder and each of its ancestors, all at once or not at all:
   - `PutAsync`, `BeginUploadAsync`, `ResumeUploadAsync`: the target's parent chain. A session holds its
     lease until the first of complete, abort or dispose, exactly as it already holds its instance lease.
   - `MoveAsync`, `CopyAsync`: the destination's parent chain.
   - `EnsureFolderAsync`: the folder's own chain.
3. **A move does not lease its source.** The source is an opaque `ProviderRef` the wrapper cannot read.
   It does not need to: taking a child *out* of a folder can only make a concurrent listing say "not empty"
   while the child is still there. The worst case is an empty folder left behind. No content is lost.
4. **The empty-folder delete is exclusive.** `DeleteFolderIfEmptyAsync` takes an exclusive lease on the
   folder itself. It waits for the shared holders on that folder to leave. While it waits or holds, no new
   shared lease on that folder is granted, so a steady stream of writers cannot starve it. Because writers
   lease every ancestor, an exclusive on `a` also waits for a writer into `a/b/c`. An exclusive on `a/x`
   does not wait for `a/b/c`.
5. **The wait is bounded: 5 s.** A wait that runs out returns without calling the adapter. That is the same
   answer as "the folder is not empty", which every caller already treats as best effort (DS §5.2). A
   folder left behind is untidy. It is never a reason to fail a delete or a purge that has already committed.
6. **An adapter whose empty-folder delete is already atomic takes no lease.** It advertises
   `AdapterCapabilities.AtomicEmptyFolderDelete`, and `LeasedAdapter` then skips both the writers' shared
   leases and the delete's exclusive one. Only S3 sets it: its delete removes one marker object and leaves
   every other key under the prefix alone, so nothing that lands meanwhile can be lost, and the lease would
   only make deletes and writes wait for each other. LocalFs does not set it. Its non-recursive directory
   delete cannot lose content either, but without the lease a `PutAsync` that has just created its parent
   directory can find it removed before it opens the file and fail with directory-not-found; the lease
   closes that window.
7. **A resumed session needs its target.** `ResumeUploadAsync(serializedState)` gets no path, and an
   adapter's state names no path Core can read. So `LeasedSession.Serialize()` wraps the adapter's state as
   `{"folderLeaseTarget": "<provider path>", "adapterState": "<the adapter's own string>"}`. That is what
   goes into `uploads.provider_session_json`. `ResumeUploadAsync` unwraps it, leases the target's parent
   chain, and hands the adapter back exactly the string it wrote. A state without the envelope (a row
   written before this ADR, or JSON that is anything other than exactly those two string properties) is
   passed through unchanged, and its session takes no folder lease. An adapter with
   `AtomicEmptyFolderDelete` gets no envelope, because it takes no lease; an envelope already persisted for
   one (by the M11 build before that capability existed) is still unwrapped on resume and the adapter is
   handed its own state.

## Why per adapter instance and in-process only

ps-ps is one process (ADR-0004). Every provider call for a partition goes through the one `LeasedAdapter`
the registry holds for it, so an in-memory lock sees every writer and every deleter. No lease needs to be
persisted, shared between processes, or recovered after a crash. A crash drops every lease with the calls
that held them.

The registry swaps in a fresh instance when a partition's config changes (a reauth, an edit). For a moment
the old instance can still be finishing a call while the new one starts one, and the two have separate
maps. That is the only gap. It needs a config change landing during a delete of the very folder another
request is writing into, and it is no worse than before this ADR.

## Consequences and the cost if this is wrong

- A write into a folder that is being emptied waits for that delete's two provider calls. A delete waits at
  most 5 s for the writers in its folder (and says so at Debug when it gives up).
- **A waiting delete stalls new writes on its whole subtree.** A queued exclusive refuses new shared leases,
  and a writer leases every ancestor of its folder. So while a delete of `a` waits behind one slow writer in
  `a/b/c`, every NEW write anywhere under `a` waits too, for up to the 5 s bound. Writes outside `a` never
  wait. On S3 this would have made a `DELETE` of a file directly under a bucket (whose parent, the bucket
  folder, `NamespaceService` then offers) queue behind any in-flight `PUT` into that bucket and hold every
  new write into it for up to 5 s, for a delete that cannot lose content anyway. That is why S3 sets
  `AtomicEmptyFolderDelete` and takes no lease (decision 6). On LocalFs, Drive, OneDrive and Dropbox the
  stall is the price of the guarantee.
- A delete that times out leaves an empty folder on the provider. Nothing sweeps it later. It is harmless,
  and the next time that folder empties, the delete is offered again.
- **A leaked session holds its folders.** A session that is never completed, aborted or disposed keeps its
  shared lease, and every delete on that chain then waits 5 s and gives up. The instance lease already had
  this property; no Core path is known to leak one.
- **Re-entry costs 5 s, not a deadlock.** A flow that holds a session on a folder and then deletes that same
  folder through the same adapter waits for itself until the timeout, then carries on as "not empty". No
  such flow exists today. The bound is what keeps any future one from hanging.
- **The lease covers a session object, not a whole upload.** A multi-request upload (REST resumable, S3
  multipart) resumes its session per request and disposes it at the end of each one. Between two requests
  nothing holds the folder. On Drive, OneDrive and Dropbox the upload's temporary object does not exist
  until completion, so a delete in that gap sees an empty folder and removes it. What the completion then
  meets is provider-specific. Closing it needs Core's callers to consult the `uploads` table before offering
  a folder, which is outside the adapter wrapper. It is recorded as a residual.
- **`provider_session_json` changes shape** for sessions begun from now on. It is still JSON and still opaque
  outside `LeasedAdapter`. Rows written before this change resume unchanged. A downgrade would hand an
  adapter the envelope and fail those sessions as corrupted. That is acceptable before the first release.
- **Keys are ordinal.** On a case-insensitive provider, `a/Docs` and `a/docs` are one folder but two keys.
  ADR-0025's guard keeps ps-ps from putting two case-only siblings on one such partition, so within one
  partition the same provider folder is always spelled the same way. If that guard is ever loosened, the
  keys must be folded too.
- If this is wrong and the lease is removed, the race returns exactly as it was before M11. No stored data
  depends on the lease, apart from the session envelope, which the wrapper keeps reading.

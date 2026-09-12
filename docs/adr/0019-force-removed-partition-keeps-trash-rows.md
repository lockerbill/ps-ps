# ADR-0019: Force-removing a partition keeps its trash rows trashed

Date: 2026-09-12 · Status: Accepted (M6)

## Context

`psps partition remove --force` (FS §4.2) abandons the index entries for a partition's blobs rather than
deleting anything on the provider. Until M6 that meant one thing for every node referencing one of those
blobs: `blob_id = NULL`, `is_canonical = false`, `state = missing`.

M6 gave nodes a third state. A **trashed** node (FS §7) is not a live file at all — it is a deleted file
serving out `trash.retention`, and it is reachable only through `GET /v1/trash`, which lists rows by
`state = trashed`, and through the `trash-purge` job, which selects the same rows by `trashed_at`.

Flattening such a row to `missing` therefore does two invisible things at once: the entry disappears from
the trash listing, so nobody can see it, and it disappears from the purge job's query, so nothing will ever
clean it up. The row lives for ever, describing a deletion the user can neither inspect nor finish. And the
state would be a lie on its own terms: `missing` means "a live file whose object vanished", which is what a
rescan reports and what a user is told to re-upload. A file the user deliberately deleted is not that.

The obvious alternative — keep the whole entry intact, blob row and all, so a purge can still drop it —
is not available. `blobs.partition_id` is a non-deferrable RESTRICT foreign key on the partition being
deleted (DS §3.2), so no blob row can outlive its partition, and `nodes.blob_id` is RESTRICT in turn, so no
node may keep pointing at a blob row that has to go. The blob link is the one thing a force-remove cannot
preserve.

## Decision

A force-remove clears `blob_id` and `is_canonical` on every referencing node, as before, and sets
`state = missing` **only on nodes that are not already trashed**. A trashed node keeps `state = trashed`,
`trashed_at`, `trash_original_path`, `trash_reason` and `trash_provider_ref`.

The resulting entry is one you can see and finish, but not undo:

- `GET /v1/trash` lists it, with a null `partition` and `sha256` and a `refCount` of 0 — it is honestly an
  entry whose content is no longer accounted for anywhere.
- `POST /v1/trash/{id}/restore` is `503 PartitionUnavailable`. There is no partition to read the object
  from, and a live node pointing at no content is a worse answer than a refusal.
- `DELETE /v1/trash/{id}` and `POST /v1/trash/purge` work, index-only: the node row goes and no adapter is
  called, because there is no registered partition left to call one on.

## Consequences

The object itself is still in `.psps-trash/<nodeId>/` wherever that provider now lives, exactly as every
other force-removed object is still at its own path — FS §4.2's promise that removing a partition never
deletes provider content is unchanged, and the sidecar beside it still records the original path, so
re-adding the partition and rescanning (FS §11) rebuilds the entry with its content.

`used_bytes` accounting is unaffected: the partition row and its blob rows go together, so nothing is left
counting bytes for a provider ps-ps no longer knows about.

The price is that a trash entry can now be in a state where restore is impossible while purge is not. That
asymmetry is deliberate: the purge is the operation that finishes a deletion the user already asked for,
and refusing it would be the one way to make the row truly immortal.

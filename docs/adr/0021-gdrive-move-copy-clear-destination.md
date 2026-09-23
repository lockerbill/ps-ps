# ADR-0021: The Drive adapter clears the destination name before a move or a copy

Date: 2026-09-14 · Status: Accepted (M7)

## Context

`IStorageAdapter.MoveAsync` promises an **atomic overwrite**: "Overwrites an existing object at `to`
atomically (e.g. LocalFs uses `File.Move(overwrite: true)`) — callers never need to delete the destination
first." `CopyAsync` follows the same rule. LocalFs gets it from the filesystem and S3 gets it from
`CopyObject`, which replaces a key.

Google Drive cannot. A Drive folder is a set of ids, and the name is just a property: `files.update` with
`addParents`/`name` onto a folder that already holds a file called `report.pdf` produces a folder holding
**two** files called `report.pdf`. Drive considers that perfectly legal; ps-ps' tree does not.

The adapter's own rule for that situation (DS §7.3) is that the **oldest** `createdTime` wins wherever a name
has to identify an object — stat, listing, folder resolution. So an update that left the occupant in place
would not merely be untidy: the occupant is usually the OLDER file, so every later `StatAsync(to)` would keep
answering with the object the caller asked to replace, and the object that was moved there would be invisible.
The overwrite would look like it had silently failed.

A rename-and-retire alternative (rename the occupant to a reserved name instead of deleting it) was
considered. It trades one provider-delete path for an unbounded set of orphans that nothing ever collects, on
a provider where the user sees every one of them in the Drive UI — and Core has already trashed the previous
content by the time the adapter is called (FS §7: overwrite trashes the previous content **before** the new
object is committed), so the occupant here is not unsaved data.

## Decision

`MoveAsync(ref, to)` and `CopyAsync(ref, to)` clear the destination first:

1. `files.list` the destination parent for children called `to.Name` (`trashed = false`).
2. `files.delete` every match — all of them, not just the oldest: the point of the step is that afterwards
   the name identifies exactly one object. A move skips the file being moved, so a rename onto itself is not a
   self-delete. **Folders are never cleared:** what this ADR authorises is deleting the objects already
   carrying the destination name — a name *collision* — and on Drive `files.delete` of a folder permanently
   deletes the folder *and its entire subtree*, which is an unbounded amount of content the caller's
   overwrite never asked about; a folder at the destination name fails the move or the copy loudly instead
   (a `StorageException` naming the conflict, with no path or token in the message), and because the whole
   listing is judged before the first delete goes out, a destination holding a file *and* a folder of that
   name costs no deletes at all.
3. `files.update(id, addParents, removeParents, name)` — or `files.copy(id, {name, parents, modifiedTime})`.

FS §7's closed list of code paths allowed to delete a provider object gains this clause. It is a
provider-mechanics delete, like the S3 folder marker of ADR-0018: the caller asked for an overwrite and the
two steps are how Drive performs one.

## Consequences

- The overwrite is **not atomic** on Drive, and cannot be. There is a window between the delete and the
  update. A crash inside it leaves the destination **missing** rather than **wrong** — which is the failure
  Core can recover from, and the same shape as the trash-then-commit ordering FS §7 already relies on.
- Two extra requests (one `files.list`, one `files.delete` per occupant) per move and per copy. Occupants are
  the exception, so the usual cost is the listing alone.
- One more provider-delete path, now named in FS §7. It only ever deletes objects at the exact destination
  name the caller is overwriting; it never touches anything else in the folder, and it is not reachable from
  rescan or scrub, which still delete nothing.
- Duplicates that exist anywhere OTHER than a move/copy destination are still left alone entirely, to be
  reported as import conflicts by a rescan (DS §7.3). This ADR does not widen that.

## Amendment (2026-09-24, M10 final review): an occupant differing only by case is never cleared

The same clearing is how the OneDrive and Dropbox adapters perform the overwrite (FS §7, DS §7.4, §7.5). All
three providers resolve a destination name case-insensitively, so the occupant the clearing finds can be
spelled differently from the destination — `Report.txt` for `report.txt` — and that is a DIFFERENT object in
ps-ps' tree, which the caller never asked to replace. Deleting it would break the consequence above that the
clearing "only ever deletes objects at the exact destination name".

So every adapter's clearing compares the occupant's provider-reported leaf name (NFC) with the destination's
ordinally, and when they differ refuses the move or the copy with a `StorageConflictException` and deletes
nothing. Only an exact-name occupant is deleted. The object being moved is never an occupant to clear: Drive
skips it before the comparison (a case-only rename is Drive's plain rename), and OneDrive and Dropbox report
it as the move already done when it holds exactly the destination name, or refuse the move as a conflict when
it still carries the old spelling (a case-only rename the provider refused). OneDrive sends
`@microsoft.graph.conflictBehavior: fail` on the move and the copy, so no overwrite happens server-side where
the adapter could not judge it. The decision is unchanged — this tightens what "the objects already carrying
the destination name" means — so it is recorded here rather than in a new ADR.

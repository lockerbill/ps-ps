# ADR-0023: A provider that needs a declared upload size is a placement filter, not a prepare failure

Date: 2026-09-21 · Status: Accepted (M10)

## Context

M10 adds OneDrive. Microsoft Graph's resumable upload (`createUploadSession`) requires the object's total
length up front: every fragment's `Content-Range` header carries it, and the session itself is opened with
the total already known. An S3 multipart upload never declares a total until `CompleteMultipartUpload` (FS
§5.5), and a REST resumable upload MAY omit `size` altogether — so an upload of unknown length can reach
placement with no way to satisfy a partition that needs one.

Two shapes were open:

1. Let `UploadPreparer.PrepareOneAsync` try the candidate anyway and treat the provider's inevitable failure
   like any other prepare failure — fall back on a "capacity" or "availability" reading of whatever exception
   the adapter raises for want of a length it was never given.
2. Recognise the need up front, as a property of the adapter (`AdapterCapabilities`), and filter the
   candidate out before the adapter is ever asked to do anything.

Option 1 asks every OneDrive-shaped adapter to invent a `StorageException` subtype for "you didn't tell me how
big this is" and asks Core to interpret that invention as one of the two fallback-worthy failure kinds FS §5.4
step 6 already recognises (capacity, availability) — neither of which is true. It also means the failure is
discovered only after `EnsureFolderAsync` and whatever pre-flight the provider has already run, for a case
that is entirely predictable from the request alone (`request.Size is null`) and the partition's own adapter
capability, before either side has done any work.

## Decision

`AdapterCapabilities` gains `RequiresUploadLength`. `UploadPreparer.PrepareOneAsync`, immediately after
building the candidate's adapter and before touching anything else, checks `request.Size is null &&
adapter.Capabilities.HasFlag(RequiresUploadLength)`. If true, it throws a private `LengthRequiredException`
(not a `StorageException` — the provider was never asked anything) that `PrepareAsync`'s loop catches by name,
recording the candidate rejected with reason `"provider requires a declared upload size"` and moving on to the
next one, exactly the treatment a candidate the free-space filter already removed gets (FS §5.4 step 4a). When
every candidate is filtered this way — including the case where an explicit `X-Psps-Partition` override names
one, which by construction has no fallback — the caller gets the ordinary `507 InsufficientStorage` with the
per-partition reasons, no special-casing required.

The filter lives in `UploadPreparer`, not in `PlacementEngine`/`PlacementService` (FS §5.4 steps 1-5): the
engine works from `PartitionSnapshot` rows and never builds an adapter, and building one for every candidate
just to read a capability flag would spend exactly the adapter-construction cost `AdapterRegistry`'s caching
exists to avoid. `UploadPreparer` already walks candidates one at a time with an adapter in hand (DS §6.1 step
4) as part of the same fallback loop that already treats a quota or availability failure as "try the next
one" — this is one more reason to skip a candidate, decided one step later than the engine's own filters but
with the same effect on the client.

## Consequences

- `RequiresUploadLength` is set on the OneDrive adapter (Task 6) and nowhere else; Dropbox's
  `upload_session/start|append_v2|finish` and every existing provider need no total declared up front.
- A caller sees no difference between "the engine's free-space filter removed this partition" and "this
  partition needed a length it didn't get": both show up as an entry in `details.rejected` with a plain-English
  reason, and both count toward the same `507`.
- The cost is one flag, one guard clause, one private exception type scoped to `UploadPreparer`, and one
  `catch` arm in its loop — no adapter contract change, no new `StorageException` subtype.

This ADR also covers the DS §7.5 case-insensitive-sibling rejection landed in the same milestone step:
`UploadPreparer.PrepareOneAsync` gained a second guard alongside the one above, for the same reason it lives
here rather than in the engine — it too needs the adapter's `Capabilities` (`CaseSensitive`) and, for this one,
a `StatAsync` call the engine has no reason to make. Unlike the length filter, a case-only collision is not a
placement decision to route around: writing the object to a different partition would silently hide a real
naming conflict from the caller, so `GuardAgainstCaseOnlySiblingAsync` throws `ConflictException` (409)
instead of adding a rejection and continuing. The two guards share a home because they share a shape — both
run once per candidate, right after its adapter is built and before anything is touched on it — not because
they share an outcome.

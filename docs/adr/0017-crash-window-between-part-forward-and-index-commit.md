# ADR-0017: A crash between forwarding a part and committing its row ends the upload session

Date: 2026-09-06 · Status: Superseded (M4) — closed by `IUploadSession.RewindAsync`

> M4.1 added `IUploadSession.RewindAsync(bytesAccepted, nextPartNumber, ct)` and `UploadSessionService.ResumeAsync` now calls it with `bytes_received`/`next_part` right after `ResumeUploadAsync`, so a resumed session is put back on the recorded boundary instead of being abandoned.
> The fail-closed decision below still stands for the case a rewind cannot fix — a provider object *shorter* than the row — which is still `409 UploadCorrupted`; a crash in the forward/commit window now costs one resent part.
>
> **M7 note — Drive closes the window without losing anything.** Google Drive's resumable protocol cannot truncate a session's object, so the Drive adapter reconciles in the other direction: `RewindAsync` probes the session URI (`PUT`, `Content-Length: 0`, `Content-Range: bytes */<total or *>`), and when the `308` reports MORE committed bytes than the index recorded — exactly this window — it moves its own `sent` forward to the provider's offset and remembers `skip = committed - recorded`. The client re-sends the same part as on every other provider; the session reads its first `skip` bytes from the caller so Core's hashing stream still observes them, and simply does not forward them again. On Drive the crash window therefore costs one *re-sent* part and zero re-uploaded bytes. A probe reporting FEWER bytes is still the fail-closed case below, and a `404`/`410` on the session URI is `StorageSessionLostException` → `410 UploadExpired` (a session Drive has forgotten cannot be resumed by anyone). See `GoogleDriveUploadSessionTests.RewindAsync_skips_ahead_when_Drive_holds_a_chunk_the_index_never_recorded`.
>
> **M10 note — OneDrive closes it the same way, and the far end differently.** Microsoft Graph's upload session cannot truncate either, so `OneDriveUploadSession.RewindAsync` probes with `GET <uploadUrl>` and reads `nextExpectedRanges`: more than the index recorded is this window, and it sets the same `skip`, so the crash window costs one *re-sent* part and zero re-uploaded bytes on a second provider. The far end differs only in where the finished object is found. Graph requires the object's total in every fragment's `Content-Range`, so the fragment carrying the last byte completes the object and answers `200`/`201` with the driveItem — and the session adopts that item INTO ITS SERIALISED STATE, because a spent Graph upload URL answers `404` where Drive's answers with the resource: it is the one thing a later probe could not re-derive. See `OneDriveUploadSessionTests.RewindAsync_skips_ahead_when_Graph_holds_a_fragment_the_index_never_recorded` and `OneDriveUploadSessionTests.RewindAsync_on_an_adopted_session_asks_the_provider_nothing`.

## Context

A resumable upload forwards each part to the provider and then records it, in this order (DS §6.2): `session.WritePartAsync` runs first, outside any transaction — an adapter call must never be held inside one (ADR-0007, DS §6.1) — and the `upload_parts` row, the advanced `next_part`/`bytes_received`/`hash_state` and the re-serialised provider session are written afterwards, in one transaction.

Between those two steps there is a window. If the process dies inside it, the provider object is one part longer than the row records. On the next request the adapter refuses the persisted session state ("upload state does not match the object"), `UploadSessionService.ResumeAsync` classifies that as corruption, and `AbandonCorruptedAsync` tears the whole session down — however many gigabytes it had already forwarded.

The window is narrow but there is one per part: the FS §20 scenario-4 3 GiB / 32 MiB-part upload has roughly 96 of them. FS §19 ("resumable uploads survive restarts") and DS §4.1 ("leaves the session resumable until it expires") read as promising the opposite.

Closing it needs a "rewind the provider session to the recorded byte count" affordance on `IUploadSession`: trivial for LocalFs (`SetLength`), natural for S3 (re-upload that part number), and available on Drive and OneDrive (both expose a committed-range query). That is a change to the adapter contract, and the right time to design it is when the S3 adapter's session lands.

## Decision

M3 keeps today's fail-closed behaviour: a session whose recorded state no longer describes the provider object is abandoned — temp object deleted, reservation released, buffer files and row removed — and the next request returns `409 UploadCorrupted`. The client starts a new upload.

The limitation is written into DS §6.2, and DS §4.1's "resumable until it expires" is qualified rather than left as an unmet promise. The rewind affordance is carried into the M4 plan, where `IUploadSession` gains it alongside the S3 adapter's session.

## Consequences

- No silent corruption: a hash is never committed over bytes it did not observe. That property is preserved unconditionally, which is why fail-closed is the right default even though it is expensive.
- The cost of a crash in the window is the whole transfer, not one part. Until M4 that is a known, documented limitation rather than an accident.
- `UploadSessionServiceTests.A_crash_between_a_part_reaching_the_provider_and_its_row_commit_costs_only_that_part` drives the real sequence (in M3 it asserted the teardown; since M4.1 it asserts the resume), so the behaviour cannot change without a test saying so.
- M4 replaced this with a rewind to `bytes_received` on resume, after which the session survives the window and only the unrecorded part is resent. The adapter contract suite covers it with `RewindAsync_to_an_earlier_part_boundary_drops_the_trailing_part` and `RewindAsync_beyond_what_the_provider_holds_throws_StorageException`.

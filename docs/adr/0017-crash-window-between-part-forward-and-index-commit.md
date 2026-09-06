# ADR-0017: A crash between forwarding a part and committing its row ends the upload session

Date: 2026-09-06 · Status: accepted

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
- `UploadSessionServiceTests.A_crash_between_a_part_reaching_the_provider_and_its_row_commit_makes_the_session_unresumable` drives the real sequence, so the behaviour cannot change without a test saying so.
- M4 replaces this with `ResumeUploadAsync` rewinding to `bytes_received`, after which the session survives the window and only the unrecorded part is resent.

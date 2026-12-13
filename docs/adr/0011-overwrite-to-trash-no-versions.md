# ADR-0011: Overwrite is last-write-wins; previous content goes to trash; no version history

Date: 2026-09-03 · Status: accepted

## Context

Existing-path uploads could overwrite, keep full version history, or be rejected without an explicit flag/ETag match.

## Decision

Overwrite replaces the file; the previous content is moved to `.psps-trash/` on the same partition and retained for the trash retention window. Clients wanting protection use `If-None-Match: *`. Deletes also go to trash. No version list in the API.

## Consequences

- Compatible with rclone/aws-cli expectations of plain overwrite semantics.
- Gives accidental-overwrite/delete recovery without the storage growth and API surface of versioning.
- Trashed bytes count against partition usage until purged; provider objects are deleted only on the paths enumerated in FS §7.

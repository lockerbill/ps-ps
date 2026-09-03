# ADR-0009: Provider layout mirrors the virtual tree under a ps-ps/ root

Date: 2026-09-03 · Status: accepted

## Context

Objects on a provider could be laid out mirroring the virtual folders, as a flat id-keyed store, or a hybrid.

## Decision

Every partition stores objects at `<root>/<virtual path>` (root default `ps-ps/`), with reserved subfolders `.psps-trash/`, `.psps-index/` and temporary `.psps-upload-*` names. This is the 'mirror invariant' (FS §5.2).

## Consequences

- Files remain browsable and meaningful in each provider's UI; rescan can rebuild the namespace.
- Renames and folder moves become provider operations (cheap on Drive/OneDrive/Dropbox/LocalFs; copy+delete on S3), executed as jobs for subtrees.
- Rejected: flat id store (instant moves, trivial dedup, but opaque provider UI and index-dependent recovery).

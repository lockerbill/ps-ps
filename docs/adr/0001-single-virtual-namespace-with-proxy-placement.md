# ADR-0001: Single virtual namespace with proxy-decided placement

Date: 2026-09-03 · Status: accepted

## Context

The user must be able to treat many cloud accounts as one storage. Four models were considered: visible mount points per account; a single virtual namespace where the proxy places each file on one partition; the same plus chunking/striping of large files across partitions; the same plus N-way replication.

## Decision

One virtual folder tree. Each file lives whole on exactly one partition chosen by the placement engine (FS §5). No striping, no replication in v1.

## Consequences

- Accounts become invisible partitions, which is the stated key requirement.
- Whole-file placement keeps every provider account independently useful and browsable; losing one account loses only the files on it, never a slice of every file.
- Requires a proxy-owned metadata index (ADR-0007) and a migration facility (FS §9) so partitions can be added, drained and rebalanced.
- Rejected: visible mount points (pushes the partition problem onto the user); striping (a lost account corrupts many files, complex recovery, incompatible with plaintext browsability); replication (halves capacity; can be added later as a per-rule option without changing the model).

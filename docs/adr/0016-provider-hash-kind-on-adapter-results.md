# ADR-0016: Adapters report which hash a provider hash is

Status: accepted (2026-09-04)

## Context

`blobs.provider_hash` stores whatever hash the provider gives us for an object, and
`blobs.provider_hash_kind` says which algorithm that is (`md5|sha256|quickxor|dropbox|composite-etag`, DS
§3.2). The integrity scrub (FS §10) compares the stored provider hash with what the provider reports later,
and it can only do that if it knows the algorithm.

Until now Core inferred the kind from the shape of the adapter's `PutResult`: `putResult.Md5 is not null ?
"md5" : null`. That inference is wrong for every provider whose native hash is not MD5. S3 returns an ETag
that is an MD5 for single-part objects and a composite hash otherwise; OneDrive returns quickXorHash; Dropbox
returns its own content hash. The adapter is the only component that knows which one it got.

## Decision

`PutResult` and `ObjectInfo` carry `string? ProviderHashKind` alongside `ProviderHash`. Adapters set it (null
when the provider gave no hash); LocalFs sets `"md5"` for the MD5 it computes while writing. Core copies the
value verbatim into `Blob.ProviderHashKind` and never infers it from which other fields are populated.

## Consequences

- Adding a provider whose hash is not MD5 needs no Core change, and cannot silently mislabel its hash.
- Every adapter must set the field explicitly; the contract suite asserts LocalFs reports `md5`.
- Existing rows are unaffected: the value M1 wrote for LocalFs uploads was already `md5`.

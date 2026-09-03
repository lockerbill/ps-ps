# ADR-0015: ICU globalization is required (no invariant mode) because NFC normalisation needs it

Date: 2026-09-03 · Status: accepted

## Context

DS §2 and IMPLEMENTATION_PLAN M0 asked for `<InvariantGlobalization>true</InvariantGlobalization>` to keep the image small and culture-independent. FS §3.1 requires every path to be stored NFC-normalised. Verified on 2026-09-03 with the `mcr.microsoft.com/dotnet/sdk:10.0` Linux image: with `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1`, `"é".Normalize(NormalizationForm.FormC)` returns the input unchanged (length 2) and `IsNormalized()` reports `true`; with ICU available the same call returns the single precomposed character. Invariant mode therefore silently disables normalisation on Linux (Windows uses the OS API and is unaffected), which would let the same name exist twice in the index in different Unicode forms and break the mirror invariant.

## Decision

`InvariantGlobalization` is `false` for every project. The runtime image is `mcr.microsoft.com/dotnet/aspnet:10.0` (Debian, ships `libicu`). All ordering and comparison of paths and names still uses ordinal (`StringComparison.Ordinal`, SQLite `BINARY`) semantics; ICU is used only for normalisation.

## Consequences

- DS §2 and IMPLEMENTATION_PLAN M0 are amended to say `InvariantGlobalization=false`.
- The container image is ~30 MB larger than the invariant/chiseled variant would be. Accepted.
- Alpine or chiseled base images would need `libicu` added explicitly; documented in `deploy/README.md` (M11).
- Rejected: hand-written NFC tables in `Psps.Core` (large, error-prone, duplicates ICU); accepting un-normalised names on Linux (violates FS §3.1).

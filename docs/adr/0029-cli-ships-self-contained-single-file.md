# ADR-0029: The CLI ships as a self-contained single-file executable, not AOT

Date: 2026-09-27 · Status: Accepted (M11)

Amended (M12.8): `DebugType=embedded` now lives in `Directory.Build.props`, under the same `PublishSingleFile` condition, rather than in `Psps.Cli.csproj` — so every project the CLI references embeds its pdb in its own DLL too, and a single-file publish ships no companion pdb at all (`VersionTests.A_single_file_publish_embeds_every_pdb`).

## Context

FS §19 asks for the CLI as "native executables for Windows, macOS and Linux" — one file, no installed .NET
runtime required. .NET 10 offers two ways to get there:

1. **Native AOT** (`PublishAot=true`): the smallest, fastest option — roughly 20 MB, no JIT, and the option
   IP M11 step 3 originally named ("via `dotnet publish -p:PublishAot=true` where the dependency set allows,
   else self-contained single-file").
2. **Self-contained single-file** (`SelfContained=true` + `PublishSingleFile=true`): the whole runtime and
   every managed dependency bundled into one executable that self-extracts at startup. Larger — roughly
   70–100 MB per binary for this CLI — and it still carries a JIT.

`src/Psps.Cli` is one binary that also hosts `serve` (`ServeCommand.Build`, `PspsServer.BuildApp`), which
pulls in ASP.NET Core minimal APIs, EF Core (SQLite), AWSSDK.S3, and Google.Apis.Drive.v3. All four are
reflection-heavy in ways Native AOT's trimmer cannot see through on its own:

- ASP.NET Core's minimal API model binding and `Microsoft.AspNetCore.OpenApi`'s schema generation both build
  on runtime reflection over request/response types; the framework's own AOT support targets a narrower,
  purpose-built hosting model than a full minimal-API surface with OpenAPI generation switched on.
- EF Core's query pipeline and change tracking are not AOT-compatible; only its precompiled-model workflow
  is, which is a design-time step this project has not adopted and would add to every model change.
  Microsoft.Data.Sqlite itself works under AOT, but `Psps.Index`'s use of the full `Microsoft.EntityFrameworkCore.Sqlite` provider does not.
- The AWS SDK for .NET (AWSSDK.S3, AWSSDK.Core) documents itself as not AOT-compatible: request marshalling
  and its pluggable pipeline both walk types by reflection.
- Google.Apis.Drive.v3 (and Google.Apis.Auth underneath it) build request/response bodies through
  `Newtonsoft.Json`-based reflection with no annotations for the trimmer or the AOT analyzer.

Getting any one of these to publish under `PublishAot=true` would mean vendoring or forking it, adding
source-generated model binding, moving to EF Core's precompiled queries, or dropping the official SDKs for a
hand-rolled REST client per provider. That is a project of its own, disproportionate to what M11 — the
project's last milestone — has room for, and it would need re-doing at every SDK upgrade that changes what
the trimmer can see. Trying `PublishAot=true` against the real `src/Psps.Cli` project set and reading the
analyzer's own output would confirm the specific failures, but the shape of the problem — four large,
reflection-based dependencies with no first-party AOT story between them — is already clear from what each
one documents about its own AOT support.

## Decision

Ship the CLI as **self-contained, single-file**, not AOT. `IMPLEMENTATION_PLAN.md` M11 step 3 changes from
"via `dotnet publish -p:PublishAot=true` where the dependency set allows, else self-contained single-file" to
"self-contained single-file" outright: there is exactly one CLI project, and it always carries the four
dependencies above, so there is no subset of builds for which AOT was ever going to apply.

`src/Psps.Cli/Psps.Cli.csproj` gets a `Condition="'$(PublishSingleFile)'=='true'"` property group:
`SelfContained=true`, `IncludeNativeLibrariesForSelfExtract=true` (native dependencies — SQLite's, mainly —
bundled into the one file rather than left beside it), `EnableCompressionInSingleFile=true` (the 70–100 MB
otherwise ends up closer to 150 MB uncompressed), `DebugType=embedded` (this project's own PDB folds into its
own DLL before bundling, rather than shipping as a companion file). No trimming: `PublishTrimmed` is left
unset, for the same reason AOT is out — the same four dependencies are not trim-safe either, and a trimmed
build that runs until it hits a trimmed-away reflection path is worse than a large binary that always works.

The three release binaries (`win-x64`, `osx-arm64`, `linux-x64` — IP M11 step 3) are each published on that
OS's own GitHub-hosted runner (`.github/workflows/release.yml` job `cli`), so none of the three needs a
cross-compilation toolchain: `dotnet publish -r <rid> -p:PublishSingleFile=true` produces one executable per
platform natively.

## Consequences and the cost if this is wrong

- **Binaries are ~70–100 MB instead of ~20 MB.** That is the concrete cost named in the brief for choosing
  this over AOT. Compressed (`EnableCompressionInSingleFile`), the download is smaller than the on-disk
  cost; the first run decompresses to a temp extraction directory before executing.
- **Startup pays a JIT and a one-time extraction**, not just AOT's already-compiled code. Unmeasured here,
  but the CLI's own commands are short-lived processes (`ls`, `stat`, `cp`, …), not a long-running server —
  `serve` itself still runs framework-dependent inside the Docker image (`deploy/Dockerfile` never sets
  `PublishSingleFile`), so this cost lands on CLI invocations only, not on the deployed server.
- **If this is wrong** — a future dependency swap removes the AOT blockers, or the project accepts EF Core's
  precompiled-model workflow — moving to `PublishAot=true` is a `Psps.Cli.csproj` change plus whatever each
  now-AOT-clean dependency needs (trimmer annotations, a precompiled model, source-generated binding), with no
  data or wire format to migrate: the CLI talks to the server over the same REST API either way.
- Nothing about `deploy/Dockerfile`'s own publish changes: it stays framework-dependent (`dotnet publish`
  with no `PublishSingleFile`), because the image already carries the `mcr.microsoft.com/dotnet/aspnet:10.0`
  runtime and gets nothing from bundling it a second time into one file.

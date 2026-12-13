# ADR-0022: OneDrive and Dropbox authenticate with PKCE; the verifier is an opaque, server-only `OAuthStart.FlowState`

Date: 2026-09-21 · Status: Accepted (M10)

## Context

ADR-0020 made the OAuth flow server-mediated because a Drive authorisation-code exchange has to be
authenticated as the OAuth client — `client_id` **and** `client_secret` — and the secret belongs on the
server, not on every machine that runs `psps`.

Neither Microsoft Entra ID nor Dropbox will issue a `client_secret` to that kind of registration at all.
Entra ID's app-registration wizard for a "public client / native" application — the type a desktop tool
without a backend is meant to register as — has no secret field; Dropbox's app console draws the same line
between a "scoped app" and a server-side one. Registering as a confidential app instead just moves the
problem ADR-0020 already solved back a step: the app registration portal would hand out a secret this server
would then have to hold and rotate for no security benefit, since anyone who reads the client id out of the
open-source CLI can already impersonate the "confidential" client.

The standard answer for a public client is PKCE (RFC 7636): the client that starts the flow proves it is the
same one that finishes it by generating a `code_verifier`, sending its SHA-256, base64url `code_challenge` on
the consent URL, and presenting the verifier itself at the token endpoint. No secret is issued or stored.

The verifier is single-use, minted at `Start` and spent at `ExchangeCodeAsync` — the same two calls
`IOAuthFlow` already has, on either side of the same `OAuthStateStore`-held wait ADR-0020 built for the
`state` parameter. It needs nowhere new to live.

## Decision

`IOAuthFlow` gains two provider-neutral additions, both defaulting to Drive's confidential-client behaviour so
nothing has to change to keep supporting Drive:

- `bool RequiresClientSecret => true`. `OAuthClientResolver.Resolve` takes it as `secretRequired`: a missing
  `clientId` is always a `ValidationException` naming the setting key (nothing changes there), but a missing
  `clientSecret` is one only when the flow says it needs a secret. `OAuthClientCredentials.ClientSecret`
  becomes `string?` to carry "this client has none" through the type rather than as an empty string.
- `OAuthStart` gains `string? FlowState`, and `ExchangeCodeAsync` gains a matching `string? flowState`
  parameter. A public-client flow's `Start` calls `PkceChallenge.Create()` (`Psps.Core.Auth`: a 32-byte
  base64url verifier and its S256 challenge), puts `code_challenge`/`code_challenge_method=S256` on the
  consent URL, and returns the verifier as `FlowState`. Drive's flow needs neither and returns/ignores null.

`FlowState` is **opaque to Core** — it never inspects or validates the value, only carries it — and it
**never leaves the server**:

1. `PartitionService.BeginOAuthAsync`/`BeginReauthAsync` call `flow.Start`, then
   `OAuthStateStore.AttachFlowState(pending.State, start.FlowState)` to file the verifier against the pending
   flow (which already holds the client credentials the URL was built with, per ADR-0020), and return
   `start with { FlowState = null }`.
2. The REST DTO (`OAuthStartJson`) has no property for it, so there is no field a client library could even
   accidentally deserialise it into.
3. `AddWithOAuthAsync`/`CompleteReauthAsync` read `pending.FlowState` back off the state store and pass it
   into `ExchangeCodeAsync` as `flowState`, where a public-client flow sends it as `code_verifier`.

The same milestone adds `RefreshTokenSource` (`Psps.Core.Auth`) for the piece PKCE does not touch: turning the
long-lived refresh token both new adapters get back into short-lived access tokens (RFC 6749 §6). It is
`HttpClient` and `System.Text.Json` only — no provider SDK — because it is shared by OneDrive and Dropbox and
belongs in Core the same way `IOAuthFlow` does. It takes the adapter's own error mapper as a delegate rather
than mapping errors itself, so a refused refresh is scrubbed and classified (including the `invalid_grant` →
permanent-failure marking `GoogleDriveErrors` already does for Drive) exactly the way every other call on that
provider is.

## Consequences

- `IOAuthFlow.RequiresClientSecret` defaults to `true`, so Drive and any future confidential-client provider
  need not implement it at all; only a public client overrides it.
- `OAuthClientCredentials.ClientSecret` and `OAuthStart`/`ExchangeCodeAsync`'s `flowState` are the only shape
  changes to the M7 contract. `GoogleDriveOAuthFlow` ignores `flowState` and guards its own `ClientSecret`
  read (it is still required for Drive) with the same `ArgumentException.ThrowIfNullOrEmpty` style the rest of
  the flow uses.
- A verifier that never reaches the API also never reaches a log line, a CLI stdout capture or a browser
  history entry — the same property ADR-0020 wanted for the client secret, extended to the one new secret this
  flow introduces.
- Cost: one nullable field on two records, one parameter on one method, and one new store method
  (`OAuthStateStore.AttachFlowState`). No change to the `state` parameter's own handling, TTL or single-use
  semantics.
- Rotating a refresh token `RefreshTokenSource` receives mid-flight is held in memory only; the partition's
  encrypted config keeps the token it was created or last reauthorised with until a later task teaches the
  adapters (or a background job) to write the rotated value back. Documented as a known limitation of the
  M10.2 step, not a gap this ADR was meant to close.

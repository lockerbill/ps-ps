# ADR-0020: The server runs both halves of an OAuth flow; the CLI only relays the code

Date: 2026-09-14 · Status: Accepted (M7)

## Context

FS §4.2 said, of adding a Drive/OneDrive/Dropbox partition, that "the CLI runs the authorisation flow and
hands the resulting refresh token to the server". Implementing M7 made the cost of that sentence plain.

An authorisation-code exchange is not one call, it is two. The browser redirect gives back a short-lived
**code**; turning that code into a refresh token is a POST to the provider's token endpoint that must be
authenticated as the OAuth client — with `client_id` **and** `client_secret`. So "the CLI runs the flow"
means "the CLI holds the OAuth client secret".

That is the wrong place for it. The server already has one (FS §18: `providers.gdrive.clientId` /
`clientSecret`), because a partition's later token refreshes happen server-side, on a schedule, with no CLI
anywhere. Putting a second copy on every machine that runs `psps` would mean the secret travels in shell
history, in `--client-secret` arguments, in profiles files and in whatever the user pastes into a chat
window while debugging — for no gain, since the server must have it regardless.

The refresh token is worse. It is the long-lived credential, and it would exist in plaintext in the CLI
process and then cross the wire in the create request, when the server is perfectly able to obtain it
directly and store it encrypted (DS §9.1) without it ever being outside the process that needs it.

The one thing the CLI genuinely must do is own the **redirect**: a desktop OAuth client redirects to
`http://127.0.0.1:<port>/…`, and only the machine the user's browser is on can listen there. The server
cannot, and a public callback URL on the server would mean registering one and routing it back — more
moving parts, and a public endpoint accepting authorisation codes.

## Decision

The flow is **server-mediated**. The CLI opens a loopback listener and relays; the server does everything
that involves a secret.

1. The CLI opens `http://127.0.0.1:<ephemeral>/callback/` and calls
   `POST /v1/partitions/oauth/start { provider, redirectUri, clientId?, clientSecret? }`.
2. The server resolves the OAuth client (partition config first, then `providers.<kind>.*`), builds the
   consent URL through `IOAuthFlow.Start`, and returns `{ state, authorizationUrl }`. The pending flow —
   including any client credentials the request supplied — is held in memory by `OAuthStateStore`, keyed by
   a single-use `state` of 32 random bytes with a ten-minute TTL.
3. The CLI prints the URL and opens a browser at it (`--no-browser` prints only), then waits for the
   provider to redirect the browser to its listener. A callback that does not echo the `state` is answered
   `400` and ignored.
4. The CLI sends the code straight back: `POST /v1/partitions { …, oauth: { state, code } }` for an add, or
   `POST /v1/partitions/{id}/reauth/complete { state, code }` for a re-authorisation.
5. The server consumes the state, calls `IOAuthFlow.ExchangeCodeAsync` — the only place the client secret is
   used — and continues down the ordinary add path, or replaces `config.refreshToken` on the existing
   partition and re-runs its health check.

`--client-secret` and `PSPS_GDRIVE_CLIENT_SECRET` remain, so a user who has not configured a server-wide
client can still add a partition; the secret is then held for the length of one flow and merged into that
partition's own config, encrypted. It is never returned by the API and never logged.

An exchange the provider refuses maps to `400 Validation` ("authorisation failed"), not to the `502` a bare
`StorageAuthException` gets: a declined consent, a reused code or a mismatched redirect is a client error,
not a provider outage. The conversion is confined to the `ExchangeCodeAsync` call itself. Step 5 continues
into the ordinary add path, whose health probe, root-folder create and quota read can raise a
`StorageAuthException` of their own — insufficient scope, an app the account's admin revoked — and those keep
their `502`, because the code *was* accepted and sending the admin back to re-run the flow would be a lie.

## Consequences

The OAuth client secret exists in exactly one durable place — the server's settings, or a partition's
encrypted config — and a refresh token exists in exactly one, encrypted with the master key. A CLI on a
laptop that is later lost holds neither.

The flow needs both ends alive at once, which it did anyway: a `state` is valid for ten minutes and the
listener waits at most five, so an abandoned flow is simply run again. Because pending flows live in process
memory, a server restart mid-flow invalidates them — an acceptable trade for not writing a client secret to
the index, and unobservable in practice.

`server.publicUrl` is not involved: the redirect is the CLI's loopback URL, not a server address, so nothing
about this works differently behind a reverse proxy.

The cost is one extra round trip (`oauth/start`) compared with a CLI that exchanges the code itself, and a
provider's OAuth client must permit a loopback redirect — which is exactly what Google's "Desktop app"
client type, and its equivalents, are for.

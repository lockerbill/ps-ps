# ADR-0026: Rotated refresh tokens are written back without moving `updated_at`

Date: 2026-09-26 · Status: Accepted (M11) · Amended by ADR-0030 (M12)

## Context

M10's `RefreshTokenSource` (`Psps.Core.Auth`) kept a rotated `refresh_token` in memory only. Entra ID
(OneDrive) returns a new refresh token with every refresh, and a refresh token that goes unused for 90 days
expires. So a server up for more than 90 days since a partition's last `add`/`reauth` restarted into
`invalid_grant`, and every OneDrive partition needed `psps partition reauth` by hand. The fix is to write the
rotated token back into the partition's encrypted config. How that write works has to fit three things
already in place:

- `AdapterRegistry` caches one adapter per partition under the key `{Id}:{UpdatedAt.UtcTicks}`. Anything that
  moves `partitions.updated_at` rebuilds the adapter on its next use and retires the old one once its
  in-flight work drains. Every config write so far (PATCH, reauth) moves it on purpose.
- The adapter that rotated the token is the one holding it, and it is usually in the middle of a request.
- Writes that are not configuration changes (health, quota, breaker state) are already narrow single-column
  UPDATEs that leave `updated_at` alone, for this same cache-key reason (`IPartitionRepository`).

## Decision

1. **The token source reports the rotation.** `RefreshTokenSource` gains a trailing
   `Func<string, CancellationToken, Task>? onRotated`. It is called when a refresh response carries a
   `refresh_token` that differs from the one held, AFTER the new token is held in memory, and INSIDE the
   single-flight semaphore, so two rotations reach it strictly in order and a slow write of an older one
   can never land after a newer one. It is called with `CancellationToken.None`: the provider has already
   spent the old token, so a caller that gives up must not also abandon the write that keeps the stored
   copy alive. Anything it throws is swallowed there, as a backstop.
2. **The adapter factory wires it to `PartitionConfig.PersistSecret`.** `PartitionConfig` gains
   `Func<string, string, CancellationToken, Task>? PersistSecret` (field name, plaintext value). The OneDrive
   and Dropbox factories pass `onRotated` → `PersistSecret("refreshToken", …)` to their clients.
3. **The registry supplies it and the partition service writes it.** `AdapterRegistry` binds each adapter's
   `PersistSecret` to its partition and forwards to an `IPartitionSecretWriter`. The host's writer opens a
   DI scope per call and runs `PartitionService.PersistSecretAsync`, which accepts only a field the
   provider's `ConfigSchema` marks secret (anything else is an `ArgumentException`), encrypts it through
   `ISecretProtector`, and calls `IPartitionRepository.UpdateConfigFieldAsync`. That is one UPDATE through
   SQLite's `json_set` on `config_json`, touching that one field and no other column. **It does not move
   `updated_at`.** The writer catches every failure and logs it at Warning with the partition id and field
   name, never the value.
4. **A retired adapter does not write back.** If the registry has already retired the instance that obtained
   the token (superseded by a PATCH or a reauth, or its partition removed), the write is skipped with a
   Warning. A reauth's fresh grant must not be overwritten by a token from the grant it replaced, which an
   in-flight request on the old adapter could otherwise still rotate. This narrows that race; it does not
   close it. `CompleteReauthAsync` commits the new config first, and the old instance is retired only when
   the registry is next asked for the partition and sees the new `updated_at` (normally the health probe
   the reauth runs straight after). A rotation on the old instance inside that window is still written back
   and overwrites the new grant's token.
5. **A rotation during the add's pre-flight is kept.** `PartitionService.AddAsync` builds a throwaway
   adapter before the row exists. Its `PersistSecret` records the newest value per secret field, and the
   row is created with that value instead of the submitted one.

## Why `updated_at` does not move

`updated_at` is the registry's signal that a partition's configuration changed and its adapter must be
rebuilt. A rotated refresh token is not a configuration change: the adapter that received it already holds
it, and it is the correct adapter to keep. Moving `updated_at` would rebuild that adapter on every refresh.
On OneDrive that means every access-token lifetime, and with a strict provider every call. It would also
retire the instance mid-request, drop its warm access token and cached lookups, and with point 4 in place
throw away the NEXT rotation's write-back as well. It is the same reasoning as the health, quota and breaker
writes.

## Consequences and the cost if this is wrong

- A OneDrive partition survives a restart after any uptime; only a revoked grant, or one unused for 90 days,
  needs `reauth`. Dropbox and Drive never rotate, so the write-back never fires for them.
- The write is best-effort. If it fails (index busy past SQLite's busy timeout, partition removed at that
  moment, host shutting down) the running adapter carries on with the new token and the Warning says so. The
  cost is the pre-M11 behaviour for that one rotation: the stored token lags until the next rotation lands.
  On Entra that is harmless, because it keeps an old refresh token valid until its own expiry. On a provider
  that revokes on rotation, a restart before the next successful write-back would need a `reauth`.
- **If "the live adapter already holds it" turns out false** (a second adapter instance for the same
  partition, built from the stored config while the first is still rotating), the two instances each follow
  their own token chain and the index holds whichever wrote last. Point 4 narrows this for reauth to the
  window between the reauth's commit and the old instance's retirement (point 4); a rotation that lands in
  it leaves the old grant's token stored, and the next restart would then need another reauth on a
  strict-rotation provider (on Entra the old token stays valid, so nothing breaks). A PATCH in
  the same window remains exposed: it rebuilds from the config it read, and a strict-rotation provider would
  then see one chain's token refused. No shipping provider behaves that way, since Entra does not revoke on
  rotation and Dropbox and Drive do not rotate. If one ever does, the fix is a compare-and-swap write-back
  keyed on the token being replaced, not moving `updated_at`.
- `PartitionRepository.UpdateAsync` (PATCH, reauth) still writes `config_json` whole from the entity it
  read, so a PATCH that lands between reading the row and saving it can roll back a write-back made in that
  window. The next rotation corrects it, so the cost is the same as a failed write-back. Excluding
  `config_json` from `UpdateAsync` was not done, because reauth legitimately writes it through that path.

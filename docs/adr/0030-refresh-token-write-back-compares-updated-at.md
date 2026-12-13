# ADR-0030: The refresh-token write-back compares `updated_at`; PATCH no longer writes `config_json`

Date: 2026-10-03 · Status: Accepted (M12)

## Context

ADR-0026 writes a rotated OAuth refresh token back into the partition's encrypted config with one `json_set`
UPDATE that leaves `updated_at` alone. It left two races open, and said so:

- **Reauth (ADR-0026 point 4).** `CompleteReauthAsync` commits the new grant, and the old adapter is retired
  only when the registry is next asked for the partition. A request still running on the old adapter could
  rotate the OLD grant's token inside that window and overwrite the new grant's token. The "retired adapters
  do not write back" guard narrowed the window; it could not close it, because retirement happens after the
  commit.
- **PATCH.** `PartitionRepository.UpdateAsync` wrote `config_json` whole from the entity the PATCH had read.
  A write-back that landed between the PATCH's read and its save was rolled back to the older token.

## Decision

1. **The write-back is a compare-and-swap on `updated_at`.** `AdapterRegistry` binds each adapter's
   `PersistSecret` to the `updated_at` of the partition row it was built from, and passes it down
   (`IPartitionSecretWriter.PersistSecretAsync(partitionId, builtFromUpdatedAt, …)`,
   `PartitionService.PersistSecretAsync(partitionId, expectedUpdatedAt, …)`). `UpdateConfigFieldAsync` adds
   `AND updated_at = @expected` to its one UPDATE, compared in the stored form (unix milliseconds). It
   answers `true` when it wrote, `false` when the row has moved on, and still throws `NotFoundException` for
   a row that is gone. A PATCH or reauth that commits after the adapter was built makes the write a no-op.
   The database decides, not the race between the commit and the retirement, so ADR-0026 point 4's window is
   closed. The host's writer logs a `false` once at Warning ("superseded by a configuration change; the
   stored grant is newer"), with the partition id and field name only. The registry still skips a retired
   adapter first, as the cheap check that saves a round trip.
2. **PATCH no longer writes `config_json`.** `UpdateAsync` marks it not modified, like the health and
   counter columns. A stale PATCH copy cannot roll a write-back back. No PATCH field changes the config, so
   nothing is lost.
3. **Reauth writes the config through `ReplaceConfigAsync`.** `config_json` and `updated_at` in one UPDATE,
   no other column. The new `updated_at` re-keys the registry and turns every older adapter's write-back
   into a no-op.
4. **One write-back helper.** `PartitionConfig.WriteBackOf(field)` replaces the three copies of the
   "bind `PersistSecret` to `refreshToken`" lambda (the OneDrive and Dropbox factories and the server test
   fake). One rule for config field names, `ConfigFieldName.IsPlainIdentifier`, replaces the copies in the
   repository and the test fake.

## Consequences and the cost if this is wrong

- A reauth's new grant can no longer be overwritten by the grant it replaced. A PATCH can no longer roll a
  stored token back.
- After a PATCH, the old adapter instance's rotations are no longer stored: the PATCH moved `updated_at`, so
  they are refused. The instance the PATCH causes to be built runs on the token that was stored before the
  PATCH. That is the PATCH exposure ADR-0026 already accepted, unchanged: Entra keeps an old refresh token
  valid until it expires on its own, and Dropbox and Drive do not rotate. On a provider that revokes a
  refresh token as soon as it rotates, the rebuilt adapter would hold a spent token.
- If a strict-rotation provider ever ships, key the compare-and-swap on the token ciphertext being replaced
  instead of `updated_at`. That keeps the old instance's rotations after a PATCH, at the cost of a stored-value
  comparison on every write. It was not taken now because it changes nothing for any shipping provider.

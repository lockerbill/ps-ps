# LocalFs provider

Stores objects as plain files under `<config.path>/<partition.root>` (default root `ps-ps`), mirroring the
virtual tree one-for-one (ADR-0009). Used for local disks, mounted network shares, and every test that needs a
real provider.

## Config

| Field | Required | Meaning |
|---|---|---|
| `path` | yes | Absolute directory the partition lives in. |
| `capacityBytes` | no | Caps reported capacity instead of using the drive's free space. |
| `usedBytesCacheSeconds` | no | TTL of the used-bytes tree walk (default 60; `0` disables the cache). |

Used bytes are computed by walking the tree, which is O(files). The result is cached for
`usedBytesCacheSeconds`, so `GetQuotaAsync`/`CheckHealthAsync` can be called per placement decision without
re-walking. Between refreshes the reported value can lag; the authoritative accounting is
`partitions.used_bytes` in the index, not the provider walk.

## Path containment

Every provider path is mapped to an OS path under the partition root and then re-checked: the resolved
`Path.GetFullPath` result must be the root itself or sit under `root + <separator>` (ordinal comparison).
Anything else throws `StorageException("localfs", "path escapes the partition root")` and nothing is written.

This check is not redundant with the per-segment `..` rejection. On Windows `Path.Combine` **discards
everything to its left** when a segment is rooted, so a segment like `C:evil.txt` or `\evil.txt` would
otherwise land outside the partition root entirely.

The partition's own `root` gets the same treatment relative to `config.path`, so a partition cannot be added
with `root: ".."` or `root: "C:\\somewhere"` — `PartitionService.AddAsync` surfaces the failure as the
partition's pre-flight error.

## Windows limitations

The virtual namespace rules (FS §3.1, `PathRules`) are the same on every OS. Windows, however, cannot store
some names that the namespace allows, so on Windows only, LocalFs rejects a path segment that:

- is a reserved DOS device name, with or without an extension, case-insensitive: `CON`, `PRN`, `AUX`, `NUL`,
  `COM1`–`COM9`, `LPT1`–`LPT9` (so `NUL` and `nul.txt` are both rejected);
- ends with `.` or a space (Win32 silently trims those, so two distinct virtual names would collide on one
  file);
- contains any of `< > : " | ? * \`.

These raise `StorageException("localfs", "name not storable on this filesystem: '<segment>'")`, which the HTTP
layer maps to `502 ProviderError`. The same file uploads fine to a LocalFs partition on Linux, and to every
non-filesystem provider. Deployments that need those names on Windows should use a different partition for
them.

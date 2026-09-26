using System.Text.Json.Nodes;

namespace Psps.Core.Abstractions.Storage;

/// <summary>Adapter-facing partition config; <see cref="Config"/> has already been decrypted.
///
/// <para><see cref="PersistSecret"/> is how an adapter writes a value it learned at run time back into the
/// partition's stored config — today only a rotated OAuth <c>refreshToken</c> (DS §9.1, ADR-0026). Called as
/// <c>PersistSecret(fieldName, plaintextValue, ct)</c>, it encrypts the value and rewrites ONLY that field of
/// <c>partitions.config_json</c>, without touching <c>updated_at</c> — so the adapter registry keeps the live
/// adapter, which already holds the new value. Only schema fields marked secret are accepted. Null when there
/// is no partition row to write to: the pre-flight adapter <c>PartitionService.AddAsync</c> builds before the
/// row exists gets a capturing delegate instead, and a test's adapter may get none at all. The delegate
/// never throws for a failed write (it logs its own failure); a caller should still treat it as best-effort.</para></summary>
public sealed record PartitionConfig(
    string PartitionId,
    string Name,
    string Root,
    JsonObject Config,
    Func<string, string, CancellationToken, Task>? PersistSecret = null);

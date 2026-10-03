using System.Text.Json.Nodes;

namespace Psps.Core.Abstractions.Storage;

/// <summary>Adapter-facing partition config; <see cref="Config"/> has already been decrypted.
///
/// <para><see cref="PersistSecret"/> is how an adapter writes a value it learned at run time back into the
/// partition's stored config — today only a rotated OAuth <c>refreshToken</c> (DS §9.1, ADR-0026). Called as
/// <c>PersistSecret(fieldName, plaintextValue, ct)</c>, it encrypts the value and rewrites ONLY that field of
/// <c>partitions.config_json</c>, without touching <c>updated_at</c> — so the adapter registry keeps the live
/// adapter, which already holds the new value. The write lands only while the row still has the
/// <c>updated_at</c> the adapter was built from: after a PATCH or reauth it is a logged no-op (ADR-0030). Only
/// schema fields marked secret are accepted. Null when there is no partition row to write to: the pre-flight
/// adapter <c>PartitionService.AddAsync</c> builds before the row exists gets a capturing delegate instead, and
/// a test's adapter may get none at all. The delegate never throws for a failed write (it logs its own
/// failure); a caller should still treat it as best-effort. An adapter factory wires it through
/// <see cref="WriteBackOf"/>.</para></summary>
public sealed record PartitionConfig(
    string PartitionId,
    string Name,
    string Root,
    JsonObject Config,
    Func<string, string, CancellationToken, Task>? PersistSecret = null)
{
    /// <summary><see cref="PersistSecret"/> bound to one <paramref name="field"/>, in the shape a token
    /// source's <c>onRotated</c> callback takes (value, ct); null when <see cref="PersistSecret"/> is null, so a
    /// rotation then lives in memory only.</summary>
    public Func<string, CancellationToken, Task>? WriteBackOf(string field)
    {
        ArgumentException.ThrowIfNullOrEmpty(field);
        return PersistSecret is { } persist ? (value, ct) => persist(field, value, ct) : null;
    }
}

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Psps.Core.Adapters;
using Psps.Core.Services;

namespace Psps.Server.Hosting;

/// <summary>The host's <see cref="IPartitionSecretWriter"/>: the singleton <see cref="AdapterRegistry"/> hands
/// it a rotated refresh token, and it opens a DI scope per call to run the scoped
/// <see cref="PartitionService.PersistSecretAsync"/> (same scope-per-call pattern as
/// <see cref="ScopedJobRepository"/>).
///
/// <para>Best-effort, as the interface requires: ANY failure — the index busy, the partition removed
/// meanwhile, the host shutting down under it — is logged at Warning with the partition id and the field
/// NAME only, and swallowed. The value itself never reaches a log line, and a failed write-back never fails
/// the provider call that obtained the token (ADR-0026).</para></summary>
internal sealed class ScopedPartitionSecretWriter(
    IServiceScopeFactory scopeFactory,
    ILogger<ScopedPartitionSecretWriter> log) : IPartitionSecretWriter
{
    public async Task PersistSecretAsync(string partitionId, string field, string value, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<PartitionService>()
                .PersistSecretAsync(partitionId, field, value, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Safe to attach: the plaintext is encrypted before anything below PartitionService sees it, and no
            // exception on this path is built from the value.
            log.LogWarning(
                ex,
                "Could not write back a rotated {ConfigField} for partition {PartitionId}; the adapter keeps using it, but a restart falls back to the stored one",
                field,
                partitionId);
        }
    }
}

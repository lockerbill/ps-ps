using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Shared best-effort cleanup for a provider temp object left behind by a failed upload or copy
/// (both write to <c>.psps-upload-&lt;ulid&gt;-&lt;name&gt;</c> then move into place). Stats first since the
/// temp object may never have been created; never throws.</summary>
internal static class TempObjectCleanup
{
    public static async Task DeleteBestEffortAsync(IStorageAdapter adapter, ProviderPath tempPath)
    {
        try
        {
            var info = await adapter.StatAsync(tempPath, CancellationToken.None).ConfigureAwait(false);
            if (info is not null)
            {
                await adapter.DeleteAsync(info.Ref, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best effort: upload-cleanup (M3) sweeps anything left behind.
        }
    }
}

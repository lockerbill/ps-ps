using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Core.Services;

/// <summary>Shared best-effort cleanup for a provider temp object left behind by a failed upload or copy
/// (both write to <c>.psps-upload-&lt;ulid&gt;-&lt;name&gt;</c> then move into place). Stats first since the
/// temp object may never have been created; never throws.</summary>
internal static class TempObjectCleanup
{
    /// <summary>The reserved name prefix every upload temporary carries. <see cref="VirtualPath"/> refuses it,
    /// so no user file can ever be mistaken for one — which is what lets the <c>upload-cleanup</c> job sweep
    /// by name. The names themselves are built by <c>UploadPreparer</c> and <c>NamespaceService</c>.</summary>
    public const string NamePrefix = Uploads.UploadNames.TempPrefix;

    /// <summary>Deletes <paramref name="tempPath"/> if it is there. Returns true when an object was actually
    /// deleted, so a caller sweeping many of them can report an honest count; false when there was nothing to
    /// delete or the provider refused — the next sweep will try again.</summary>
    public static async Task<bool> DeleteBestEffortAsync(IStorageAdapter adapter, ProviderPath tempPath)
    {
        try
        {
            var info = await adapter.StatAsync(tempPath, CancellationToken.None).ConfigureAwait(false);
            if (info is null)
            {
                return false;
            }

            await adapter.DeleteAsync(info.Ref, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // Best effort: the upload-cleanup job sweeps anything left behind.
            return false;
        }
    }
}

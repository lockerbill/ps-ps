using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.GoogleDrive;

/// <summary>The adapter's resumable-upload surface (DS §6.2, §7.3): Core's multi-request sessions, and the
/// single-caller use of the same machinery by <see cref="PutAsync"/> for an object too large for one
/// <c>uploadType=multipart</c> POST. Kept out of <c>GoogleDriveAdapter.cs</c> so the protocol lives next to
/// <see cref="GoogleDriveUploadSession"/> rather than in the middle of the object operations.</summary>
internal sealed partial class GoogleDriveAdapter
{
    /// <summary>Opens a resumable session for Core (FS §6.2). The folder is resolved here, once: the session
    /// URI Drive hands back already knows where the object goes, so nothing after this needs the path again —
    /// which is why <see cref="ResumeUploadAsync"/> can rehydrate without touching the folder cache.</summary>
    public async Task<IUploadSession> BeginUploadAsync(ProviderPath path, long? totalLength, PutOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (path.IsRoot)
        {
            throw new StorageException(Provider, "begin resumable upload failed: the partition root is a folder.");
        }

        if (totalLength is < 0)
        {
            throw new StorageException(Provider, "begin resumable upload failed: the declared size is negative.");
        }

        var parentId = await RequireFolderAsync(path.Parent, ct).ConfigureAwait(false);

        return await GoogleDriveUploadSession
            .BeginAsync(_client, _pipeline, _limits, path, parentId, totalLength, options, md5: null, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Rehydrates a session from the index. No request goes out: the <see cref="IUploadSession.RewindAsync"/>
    /// Core calls immediately afterwards is the one that asks Drive what it actually holds (DS §6.2).</summary>
    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return Task.FromResult<IUploadSession>(
            GoogleDriveUploadSession.Resume(_client, _pipeline, _limits, serializedState));
    }

    /// <summary>A put above <see cref="GoogleDriveLimits.MultipartMax"/>, driven through the resumable
    /// protocol: one session, the caller's whole stream as a single part, one completing PUT. It is the same
    /// session type Core uses, with one addition — an MD5 taken in flight, so Drive's <c>md5Checksum</c> can
    /// be checked against the bytes that actually went up exactly as the multipart put checks it. That is
    /// only possible here because this caller owns the session end to end; a session Core drives spans
    /// restarts, and an in-memory hash it cannot serialise would be wrong.</summary>
    private async Task<PutResult> PutResumableAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        var parentId = await RequireFolderAsync(path.Parent, ct).ConfigureAwait(false);
        var md5 = new IncrementalMd5();

        var session = await GoogleDriveUploadSession
            .BeginAsync(_client, _pipeline, _limits, path, parentId, length, options, md5, ct)
            .ConfigureAwait(false);

        PutResult result;
        await using (session.ConfigureAwait(false))
        {
            try
            {
                await session.WritePartAsync(1, content, length, ct).ConfigureAwait(false);
                result = await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
            }
            catch
            {
                // The session is this method's alone, so a failed put must not leave one open at the
                // provider. Best effort by contract, and on its own token: the caller may have hung up, and
                // the cleanup still has to happen.
                await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }

        var md5Hex = Convert.ToHexStringLower(md5.Finish());

        if (result.ProviderHash is { } providerHash && !string.Equals(providerHash, md5Hex, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(Provider, "the object's md5Checksum does not match the uploaded content.");
        }

        return result with { Md5 = md5Hex };
    }
}

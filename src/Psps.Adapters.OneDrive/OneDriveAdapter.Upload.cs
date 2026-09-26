using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.OneDrive;

/// <summary>The adapter's resumable-upload surface (DS §6.2, §7.4): Core's multi-request sessions, and the
/// single-caller use of the same machinery by <see cref="PutAsync"/> for an object too large for one simple
/// <c>PUT …:/content</c>. Kept out of <c>OneDriveAdapter.cs</c> so the protocol lives next to
/// <see cref="OneDriveUploadSession"/> rather than in the middle of the object operations.</summary>
internal sealed partial class OneDriveAdapter
{
    /// <summary>Opens an upload session for Core (FS §6.2). No folder is resolved first: Graph addresses an
    /// item by path as readily as by id, and the <c>uploadUrl</c> it hands back already knows where the
    /// object goes — which is why <see cref="ResumeUploadAsync"/> can rehydrate without touching the path at
    /// all.</summary>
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

        return await OneDriveUploadSession
            .BeginAsync(_client, _pipeline, _limits, _hashKind, path, Full(path), totalLength, options, hasher: null, ct, _maxErrorBodyBytes)
            .ConfigureAwait(false);
    }

    /// <summary>Rehydrates a session from the index. No request goes out: the <see cref="IUploadSession.RewindAsync"/>
    /// Core calls immediately afterwards is the one that asks Graph what it actually holds (DS §6.2).</summary>
    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return Task.FromResult<IUploadSession>(
            OneDriveUploadSession.Resume(_client, _pipeline, _limits, _hashKind, serializedState, _maxErrorBodyBytes));
    }

    /// <summary>A put above <see cref="OneDriveLimits.SimpleMax"/>, driven through the upload-session
    /// protocol: one session, the caller's whole stream as a single part, and a completion that is usually
    /// the last fragment itself. It is the same session type Core uses, with one addition — a checksum of
    /// the DRIVE's own kind taken in flight, so what Graph reports in <c>file.hashes</c> can be checked
    /// against the bytes that actually went up, exactly as the simple put checks it. That is only possible
    /// here because this caller owns the session end to end; a session Core drives spans restarts, and an
    /// in-memory hash it cannot serialise would be wrong.</summary>
    private async Task<PutResult> PutResumableAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        var hasher = OneDriveHasher.For(_hashKind);

        var session = await OneDriveUploadSession
            .BeginAsync(_client, _pipeline, _limits, _hashKind, path, Full(path), length, options, hasher, ct, _maxErrorBodyBytes)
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

        if (result.ProviderHash is { } providerHash && hasher is not null && !hasher.Matches(providerHash, hasher.Finish()))
        {
            throw new StorageException(Provider, $"the object's {hasher.Kind} hash does not match the uploaded content.");
        }

        return result;
    }
}

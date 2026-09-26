using Psps.Core.Abstractions.Storage;
using Psps.Core.Hashing;
using Psps.Core.Paths;

namespace Psps.Adapters.Dropbox;

/// <summary>The adapter's resumable-upload surface (DS §6.2, §7.5): Core's multi-request sessions, and the
/// single-caller use of the same machinery by <see cref="PutAsync"/> for an object too large for one
/// <c>files/upload</c>.</summary>
internal sealed partial class DropboxAdapter
{
    /// <summary>Opens an upload session for Core (FS §6.2). No declared total is required: Dropbox's session
    /// takes appends at whatever offsets arrive, which is why this adapter does not set
    /// <see cref="AdapterCapabilities.RequiresUploadLength"/>.</summary>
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

        return await DropboxUploadSession
            .BeginAsync(_client, _pipeline, _limits, _time, Api(path), totalLength, options, hasher: null, ct, _maxErrorBodyBytes)
            .ConfigureAwait(false);
    }

    /// <summary>Rehydrates a session from the index. No request goes out: the <see cref="IUploadSession.RewindAsync"/>
    /// Core calls immediately afterwards is the one that asks Dropbox what it holds (DS §6.2).</summary>
    public Task<IUploadSession> ResumeUploadAsync(string serializedState, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        return Task.FromResult<IUploadSession>(
            DropboxUploadSession.Resume(_client, _pipeline, _limits, _time, _root, serializedState, _maxErrorBodyBytes));
    }

    /// <summary>A put above <see cref="DropboxLimits.SingleShotMax"/>: one session, the caller's whole stream
    /// as a single part (cut into appends of at most <see cref="DropboxLimits.AppendMax"/>), and a finish. The
    /// content hash is taken in flight and held against the one Dropbox reports, exactly as the single
    /// <c>files/upload</c> does — possible here because this caller owns the session end to end.
    ///
    /// <para>A failure needs no clean-up request: Dropbox has no cancel endpoint and an abandoned session
    /// expires by itself after 48 hours.</para></summary>
    private async Task<PutResult> PutResumableAsync(ProviderPath path, Stream content, long length, PutOptions options, CancellationToken ct)
    {
        var hasher = new DropboxContentHash();

        var session = await DropboxUploadSession
            .BeginAsync(_client, _pipeline, _limits, _time, Api(path), length, options, hasher, ct, _maxErrorBodyBytes)
            .ConfigureAwait(false);

        await using (session.ConfigureAwait(false))
        {
            try
            {
                await session.WritePartAsync(1, content, length, ct).ConfigureAwait(false);
                return await session.CompleteAsync(new CompleteOptions(), ct).ConfigureAwait(false);
            }
            catch
            {
                await session.AbortAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
    }
}

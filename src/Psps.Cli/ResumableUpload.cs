using Psps.Cli.Commands;
using Psps.Client;
using Psps.Core.Paths;

namespace Psps.Cli;

/// <summary>The resumable-upload driver behind <c>cp</c>'s local-to-remote path (FS §6.2, §17): begin a
/// session (or pick up the one recorded in <c>uploads.json</c> for this exact local file and destination),
/// send the parts the server still wants in order, then complete. Split out of
/// <see cref="Psps.Cli.Commands.CpCommand"/>, which still owns command wiring and the four transfer
/// directions.</summary>
internal static class ResumableUpload
{
    /// <summary>FS §6.2/§17: begin a session (or pick up the one recorded in <c>uploads.json</c> for this
    /// exact local file and destination), send the parts the server still wants in order, then complete.
    /// The state entry is written as soon as the session exists and removed once it is committed, so an
    /// interrupted run resumes where it stopped instead of re-sending everything.</summary>
    internal static async Task<NodeModel> UploadResumableAsync(
        CliContext ctx,
        PspsClient client,
        string localPath,
        VirtualPath target,
        UploadTarget options,
        string? sha256,
        long length,
        CancellationToken ct)
    {
        var statePath = ctx.Env.ResumeStatePath;
        var localFull = Path.GetFullPath(localPath);
        var mtimeMs = ResumeState.MtimeUnixMs(localPath);
        var remote = target.Value;

        var session = await ResumeSessionAsync(client, statePath, localFull, remote, options.Server, length, mtimeMs, ct).ConfigureAwait(false);

        if (session is null)
        {
            var begun = await client.BeginUploadAsync(
                new BeginUploadModel(
                    remote,
                    length,
                    sha256,
                    ContentType: null,
                    DateTimeOffset.FromUnixTimeMilliseconds(mtimeMs),
                    options.Partition,
                    Overwrite: true),
                ct).ConfigureAwait(false);

            session = (begun.UploadId, begun.PartSize, begun.NextPart);
            ResumeState.Add(statePath, new ResumeEntry(localFull, length, mtimeMs, remote, options.Server, begun.UploadId, begun.PartSize));
        }

        var (uploadId, partSize, nextPart) = session.Value;
        var lastPart = (int)((length + partSize - 1) / partSize);

        var progressWriter = ctx.Env.IsInteractive ? ctx.Env.Err : null;
        var label = $"upload {remote}";

        var file = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, CpCommand.BufferSize, useAsync: true);
        await using (file.ConfigureAwait(false))
        {
            for (var part = nextPart; part <= lastPart; part++)
            {
                var offset = (long)(part - 1) * partSize;
                var count = Math.Min(partSize, length - offset);
                file.Position = offset;

                // A slice of the open file, not a copy: the part's bytes are read straight off disk as the
                // request body is written, so nothing is ever held in memory or spooled to a temp file.
                var slice = new BoundedStream(file, count);
                var outcome = await client.UploadPartAsync(uploadId, part, slice, count, ct).ConfigureAwait(false);

                if (progressWriter is not null)
                {
                    ProgressReporting.ReportProgress(progressWriter, label, outcome.BytesReceived, length);
                }
            }
        }

        progressWriter?.WriteLine();

        var result = await client.CompleteUploadAsync(uploadId, sha256, ct).ConfigureAwait(false);
        ResumeState.Remove(statePath, localFull, remote, options.Server);

        if (sha256 is not null && !string.Equals(result.Node.Sha256, sha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"sha256 mismatch for '{localPath}': the server stored '{result.Node.Sha256}'.");
        }

        return result.Node;
    }

    /// <summary>The session recorded for this local file and destination, if the server still has it and it
    /// still describes the same content. Looked up by target alone (not yet filtered by size/mtime) so a
    /// stale entry — the local file has since changed — is found too, not just one the server has forgotten
    /// (404), let expire (410) or torn down as unresumable (409 <c>UploadCorrupted</c>). Any entry that is not
    /// resumed this way (stale content, a declared-size/path mismatch against the server's record, or a
    /// session the server has already lost) is dropped from the state file — and, since every one of those
    /// except the already-lost session still describes a live session on the server, explicitly aborted first
    /// so its reservation and provider temp object are not left behind until the 24 h TTL reaps them (a
    /// best-effort abort of an already-lost session is harmless: it swallows the same 404/410/409). The
    /// caller starts a fresh session either way.</summary>
    private static async Task<(string UploadId, long PartSize, int NextPart)?> ResumeSessionAsync(
        PspsClient client,
        string statePath,
        string localFull,
        string remote,
        string server,
        long length,
        long mtimeMs,
        CancellationToken ct)
    {
        var entry = ResumeState.FindByTarget(statePath, localFull, remote, server);
        if (entry is null)
        {
            return null;
        }

        if (entry.Size == length && entry.MtimeUnixMs == mtimeMs)
        {
            try
            {
                var status = await client.GetUploadAsync(entry.UploadId, ct).ConfigureAwait(false);
                if (status.DeclaredSize == length && string.Equals(status.Path, remote, StringComparison.Ordinal))
                {
                    return (status.UploadId, status.PartSize, status.NextPart);
                }
            }
            catch (PspsApiException ex) when (ex.Code is "NotFound" or "UploadExpired" or "UploadCorrupted")
            {
            }
        }

        await AbortAbandonedSessionAsync(client, entry.UploadId, ct).ConfigureAwait(false);
        ResumeState.Remove(statePath, localFull, remote, server);
        return null;
    }

    /// <summary>Best-effort <c>DELETE /v1/uploads/{id}</c> for a session the caller is about to drop and
    /// replace with a fresh one, so it does not sit on its reservation and provider temp object until the
    /// cleanup service reaps it at the session TTL. A session the server has already lost or torn down
    /// answers 404/410/409 to the abort too — that is not a failure, just confirmation there is nothing left
    /// to release.</summary>
    private static async Task AbortAbandonedSessionAsync(PspsClient client, string uploadId, CancellationToken ct)
    {
        try
        {
            await client.AbortUploadAsync(uploadId, ct).ConfigureAwait(false);
        }
        catch (PspsApiException ex) when (ex.Code is "NotFound" or "UploadExpired" or "UploadCorrupted")
        {
        }
    }
}

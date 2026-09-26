using System.Text.Json.Nodes;
using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.Dropbox;

/// <summary>The half of <see cref="DropboxUploadSession"/> that does not carry the caller's stream: the
/// zero-byte-append probe that reconciles ADR-0017's crash window, the finish, and the abort. Every request
/// here is replayable and therefore under the attempt timeout.</summary>
internal sealed partial class DropboxUploadSession
{
    /// <summary>Puts the session back on the boundary the index recorded (DS §6.2, ADR-0017). Dropbox has no
    /// status endpoint for a session, so the probe is a ZERO-BYTE <c>append_v2</c> at the recorded offset.
    ///
    /// <para>Its answers mean what they mean on Drive and OneDrive. Success — Dropbox holds exactly the
    /// recorded offset: the ordinary resume, a no-op. <c>incorrect_offset</c> with a <c>correct_offset</c>
    /// AHEAD — the crash window: an append reached Dropbox and its index commit was lost, so the session skips
    /// forward and the bytes the client re-sends are read (Core hashes them) but not appended again. BEHIND —
    /// Dropbox lost bytes the hash state already covers: corruption, which fails closed. <c>not_found</c> or
    /// <c>closed</c> — the session is gone: <see cref="StorageSessionLostException"/>.</para>
    ///
    /// <para>Only the serialised position is accepted: Core writes the state, <c>bytes_received</c> and
    /// <c>next_part</c> in one transaction and rewinds to exactly that row's values.</para></summary>
    public async Task RewindAsync(long bytesAccepted, int nextPartNumber, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesAccepted);
        ArgumentOutOfRangeException.ThrowIfLessThan(nextPartNumber, 1);
        EnsureOpen();

        if (bytesAccepted != BytesAccepted)
        {
            throw new StorageException(
                Provider,
                $"unreachable boundary: this upload session stands at {Text(BytesAccepted)} bytes, not {Text(bytesAccepted)}.");
        }

        var committed = await ProbeAsync(ct).ConfigureAwait(false);

        if (committed < _offset)
        {
            throw new StorageException(
                Provider,
                $"the provider holds fewer bytes ({Text(committed)}) than this upload recorded ({Text(_offset)}).");
        }

        // Accumulated against the logical position, so a second rewind to the same boundary — which now
        // probes committed == _offset — adds nothing and the call stays idempotent.
        _skip += committed - _offset;
        _offset = committed;
        _nextPart = nextPartNumber;
    }

    /// <summary><c>upload_session/finish {cursor, commit}</c> with an empty body, answered with the file's
    /// metadata, whose size — and, for a single-caller put, content hash — is checked against what went up.
    ///
    /// <para><b>Retried, with the retry trap closed.</b> A finish whose success is lost in transit is retried
    /// by the pipeline and then meets a session Dropbox has already closed. Reporting that as a lost session
    /// would throw away a good upload, so when a RETRY (never a first attempt) answers "session gone" the
    /// commit path is looked up: a file there of exactly the uploaded size is the one this finish committed,
    /// and it is adopted. The path is a temporary Core named for this upload alone, which is what makes the
    /// adoption safe.</para></summary>
    public async Task<PutResult> CompleteAsync(CompleteOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureOpen();

        if (_skip != 0)
        {
            throw new StorageException(
                Provider,
                $"cannot complete: the provider is {Text(_skip)} bytes ahead of what the index recorded, and those bytes have not been hashed.");
        }

        if (_total is { } total && _offset != total)
        {
            throw new StorageException(
                Provider,
                $"cannot complete: this upload holds {Text(_offset)} bytes, not the {Text(total)} it declared.");
        }

        var argument = Cursor(_offset);
        argument["commit"] = DropboxAdapter.CommitInfo(_path, mtime: null);
        if (_mtime is not null)
        {
            argument["commit"]!["client_modified"] = _mtime;
        }

        var attempts = 0;
        DropboxEntry entry;
        try
        {
            entry = await _pipeline.ExecuteAsync(
                async token =>
                {
                    attempts++;

                    // Under the longer completion bound: Dropbox assembles the whole object before it answers,
                    // and a finish cut off at the ordinary 100 s is retried into a session already closed.
                    using var response = await _client.SendCompletionAsync(
                        () => DropboxClient.UploadRequest("files/upload_session/finish", argument, new MemoryStream([]), 0),
                        HttpCompletionOption.ResponseHeadersRead,
                        token).ConfigureAwait(false);

                    using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);

                    if (!response.IsSuccessStatusCode)
                    {
                        throw DropboxErrors.ForSession(
                            await DropboxErrors.FromResponseAsync(response, CompleteOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false),
                            CompleteOperation);
                    }

                    return DropboxJson.ReadMetadata(await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false), CompleteOperation);
                },
                retry: true,
                CompleteOperation,
                ct).ConfigureAwait(false);
        }
        catch (StorageSessionLostException) when (attempts > 1)
        {
            entry = await AdoptCommittedAsync(ct).ConfigureAwait(false)
                ?? throw new StorageSessionLostException(
                    Provider,
                    $"{CompleteOperation} failed: the provider closed the session and holds no file of the uploaded size at its path.");
        }

        var result = DropboxAdapter.Verified(entry, _offset, _hasher?.FinishHex(), CompleteOperation);
        _finished = true;
        return result;
    }

    /// <summary>Dropbox has no cancel endpoint — an idle session simply expires after 48 hours — so abort
    /// sends nothing. The session is finished all the same, so it can never be serialised or written to
    /// again.</summary>
    public Task AbortAsync(CancellationToken ct)
    {
        _finished = true;
        return Task.CompletedTask;
    }

    /// <summary>The probe: a zero-byte append at the recorded offset. Retried — it appends nothing, so a
    /// repeat changes nothing — and replayable, so it sits under the attempt timeout.</summary>
    private async Task<long> ProbeAsync(CancellationToken ct)
    {
        var argument = Cursor(_offset);
        argument["close"] = false;

        return await _pipeline.ExecuteAsync(
            async token =>
            {
                using var response = await _client.SendAsync(
                    () => DropboxClient.UploadRequest("files/upload_session/append_v2", argument, new MemoryStream([]), 0),
                    replayable: true,
                    HttpCompletionOption.ResponseHeadersRead,
                    token).ConfigureAwait(false);

                if (response.IsSuccessStatusCode)
                {
                    return _offset;
                }

                using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);
                var mapped = DropboxErrors.ForSession(
                    await DropboxErrors.FromResponseAsync(response, ProbeOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false),
                    ProbeOperation);

                if (DropboxErrors.HasSummary(mapped, "incorrect_offset") && DropboxErrors.CorrectOffsetOf(mapped) is { } correct)
                {
                    return correct;
                }

                throw mapped;
            },
            retry: true,
            ProbeOperation,
            ct).ConfigureAwait(false);
    }

    /// <summary>The file a lost finish committed, if the commit path holds one of exactly the uploaded size —
    /// looked up at most <see cref="DropboxLimits.FinishLookupAttempts"/> times with a doubling wait between,
    /// because a file Dropbox has only just committed may not be visible to a metadata read yet.</summary>
    private async Task<DropboxEntry?> AdoptCommittedAsync(CancellationToken ct)
    {
        var delay = _limits.EffectiveFinishLookupDelay;

        for (var attempt = 1; ; attempt++)
        {
            if (await LookupCommittedAsync(ct).ConfigureAwait(false) is { } found)
            {
                return found;
            }

            if (attempt >= _limits.FinishLookupAttempts)
            {
                return null;
            }

            await Task.Delay(delay, _time, ct).ConfigureAwait(false);
            delay += delay;
        }
    }

    private async Task<DropboxEntry?> LookupCommittedAsync(CancellationToken ct)
    {
        try
        {
            var entry = await _pipeline.ExecuteAsync(
                async token =>
                {
                    using var response = await _client.SendAsync(
                        () => DropboxClient.RpcRequest("files/get_metadata", new JsonObject { ["path"] = _path }),
                        replayable: true,
                        HttpCompletionOption.ResponseHeadersRead,
                        token).ConfigureAwait(false);

                    using var read = TimedGate.Armed(token, _client.Time, _client.AttemptTimeout);

                    if (!response.IsSuccessStatusCode)
                    {
                        throw await DropboxErrors.FromResponseAsync(response, CompleteOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                    }

                    return DropboxJson.ReadMetadata(await response.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false), CompleteOperation);
                },
                retry: true,
                CompleteOperation,
                ct).ConfigureAwait(false);

            return entry.Kind == DropboxEntryKind.File && entry.Size == _offset ? entry : null;
        }
        catch (StorageNotFoundException)
        {
            return null;
        }
    }
}

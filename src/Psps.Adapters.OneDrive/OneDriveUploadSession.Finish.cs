using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.OneDrive;

/// <summary>The half of <see cref="OneDriveUploadSession"/> that FINISHES an upload rather than feeding it:
/// the <c>GET uploadUrl</c> probe that reconciles ADR-0017's crash window, the completing PUT, and the
/// best-effort cancel. Kept beside the fragment machinery rather than in it because these three share the
/// property that none of them carries the caller's stream — and because the file is easier to read when the
/// protocol's two halves are not interleaved.</summary>
internal sealed partial class OneDriveUploadSession
{
    /// <summary>Puts the session back on the boundary the index recorded (DS §6.2, ADR-0017) by asking Graph
    /// what it still wants: <c>GET uploadUrl</c>, answered with <c>nextExpectedRanges</c>.
    ///
    /// <para>Three answers, three meanings. Equal to what the state recorded — the ordinary resume, and a
    /// no-op. MORE than the state recorded — the crash window: a fragment reached Graph and its index commit
    /// was lost, so the session skips forward instead of throwing the upload away, and the bytes the client
    /// is about to re-send are read from it (Core hashes them) but not forwarded a second time. FEWER —
    /// corruption: the hash state describes bytes the provider does not have, which no rewind can fix, so it
    /// fails closed and Core answers 409 <c>UploadCorrupted</c>.</para>
    ///
    /// <para>A session whose object a fragment already finished asks nothing at all: its URL is spent, and
    /// the <c>404</c> a probe would meet would turn a good upload into a lost session. That is the far end of
    /// the same crash window, and here the state carries the answer rather than the provider.</para>
    ///
    /// <para>Like S3's and Drive's sessions this accepts only the serialised position. Core writes
    /// <c>provider_session_json</c>, <c>bytes_received</c> and <c>next_part</c> in one transaction and rewinds
    /// to exactly that row's values, so any other position is one this session cannot account for.</para></summary>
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

        if (_item is not null)
        {
            _nextPart = nextPartNumber;
            return;
        }

        var committed = await ProbeAsync(ct).ConfigureAwait(false);

        if (committed < _sent)
        {
            throw new StorageException(
                Provider,
                $"the provider holds fewer bytes ({Text(committed)}) than this upload recorded ({Text(_sent)}).");
        }

        // The skip accumulates against the logical position, so a second rewind to the same boundary — which
        // now reports committed == _sent — adds nothing and the call stays idempotent.
        _skip += committed - _sent;
        _sent = committed;
        _nextPart = nextPartNumber;
    }

    /// <summary>Finishes the object with one last PUT carrying the tail, or reports the driveItem a fragment
    /// already handed back. An adopted item short-circuits the request entirely: that upload URL is spent,
    /// and asking it again would answer <c>404</c> and turn a good upload into a lost session.</summary>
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

        var uploaded = _sent + _tail.Length;

        if (uploaded != _total)
        {
            throw new StorageException(
                Provider,
                $"cannot complete: this upload holds {Text(uploaded)} bytes, not the {Text(_total)} it declared.");
        }

        var body = _item is { } adopted
            ? adopted.ToJsonString()
            : await _pipeline.ExecuteAsync(
                async token =>
                {
                    // Under the longer completion bound: Graph assembles the object before it answers.
                    using var request = new HttpRequestMessage(HttpMethod.Put, _url) { Content = FinalContent() };
                    using var message = await _client
                        .SendRawCompletionAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
                        .ConfigureAwait(false);

                    using var read = TimedGate.Armed(_client.Time, _client.AttemptTimeout, token);

                    return message.IsSuccessStatusCode
                        ? await message.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false)
                        : throw await OneDriveErrors.FromSessionResponseAsync(message, CompleteOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                },
                retry: false,
                CompleteOperation,
                ct).ConfigureAwait(false);

        // From here the object exists on the drive whatever its driveItem says, so the session is spent.
        _finished = true;

        var item = GraphJson.ReadItem(body, CompleteOperation);

        if (item.Size != uploaded)
        {
            throw new StorageException(
                Provider,
                $"the completed object's size is {Text(item.Size)}, not the {Text(uploaded)} bytes uploaded.");
        }

        var providerHash = ProviderHashOf(item);

        return new PutResult(
            OneDriveRefs.ToRef(item.Id),
            uploaded,
            Md5: null,
            item.Sha256Hash,
            providerHash,
            item.ETag,
            providerHash is null ? null : _hashKind);
    }

    /// <summary>Cancels the session with a <c>DELETE</c> of its upload URL. Best effort on purpose: Graph
    /// keeps no partial object for a cancelled session, so an upload URL it will not drop leaks nothing but
    /// itself and expires on its own — failing a caller's teardown over that would be worse than letting it
    /// lapse.
    ///
    /// <para><b>An adopted session sends nothing at all.</b> A fragment that answered with a driveItem has
    /// already CREATED the object: the upload URL is spent, and a <c>DELETE</c> against it is at best a
    /// no-op and at worst something this code cannot promise will leave the finished item alone. The temp
    /// object that is left behind is <c>upload-cleanup</c>'s to sweep — exactly as it is on the Drive path
    /// where a hash mismatch rejects an object that is already on the provider (FS §7).</para></summary>
    public async Task AbortAsync(CancellationToken ct)
    {
        if (_finished)
        {
            return;
        }

        if (_item is null)
        {
            try
            {
                await _pipeline.ExecuteAsync(
                    async token =>
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Delete, _url);
                        using var message = await Send(request, carriesCallerBody: false, token).ConfigureAwait(false);

                        if (message.IsSuccessStatusCode)
                        {
                            return true;
                        }

                        using var read = TimedGate.Armed(_client.Time, _client.AttemptTimeout, token);
                        throw await OneDriveErrors.FromSessionResponseAsync(message, AbortOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                    },
                    retry: true,
                    AbortOperation,
                    ct).ConfigureAwait(false);
            }
            catch (StorageException)
            {
                // Already gone, refused, or unreachable — see the summary: there is nothing left to clean up.
            }
        }

        _finished = true;
    }

    /// <summary>Asks Graph how much of the object it holds. A body-less request, so unlike a fragment it is
    /// safe for the pipeline to retry.</summary>
    private async Task<long> ProbeAsync(CancellationToken ct) =>
        await _pipeline.ExecuteAsync(
            async token =>
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, _url);
                using var message = await Send(request, carriesCallerBody: false, token).ConfigureAwait(false);

                using var read = TimedGate.Armed(_client.Time, _client.AttemptTimeout, token);

                if (!message.IsSuccessStatusCode)
                {
                    throw await OneDriveErrors.FromSessionResponseAsync(message, ProbeOperation, _client.Time, _maxErrorBodyBytes, read.Token).ConfigureAwait(false);
                }

                var body = await message.Content.ReadAsStringAsync(read.Token).ConfigureAwait(false);

                return GraphJson.ReadNextExpectedStart(body, ProbeOperation)
                    ?? throw new StorageException(Provider, $"{ProbeOperation} failed: the provider's expected range could not be read.");
            },
            retry: true,
            ProbeOperation,
            ct).ConfigureAwait(false);

    /// <summary>The completing PUT's body: the tail, with the range it occupies. A zero-byte object leaves
    /// nothing to place, and Graph has no <c>Content-Range</c> that describes no bytes, so that one request
    /// carries none.</summary>
    private ByteArrayContent FinalContent()
    {
        var content = new ByteArrayContent(_tail);
        content.Headers.ContentLength = _tail.Length;

        if (_tail.Length > 0)
        {
            content.Headers.TryAddWithoutValidation("Content-Range", $"bytes {Text(_sent)}-{Text(_sent + _tail.Length - 1)}/{Text(_total)}");
        }

        return content;
    }

    /// <summary>The item's checksum OF THE KIND THIS PARTITION SPEAKS, and no other: recording a hash whose
    /// kind the partition does not advertise would make every later scrub compare the wrong thing
    /// (ADR-0016).</summary>
    private string? ProviderHashOf(GraphItem item) => OneDriveAdapter.ProviderHashOf(item, _hashKind);
}

using Microsoft.Extensions.Logging;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Hashing;
using Psps.Core.Streams;

namespace Psps.Core.Services;

/// <summary>The part-by-part half of <see cref="UploadSessionService"/> (DS §6.2): the forward / buffer /
/// idempotent-resend decision, ordered forwarding into the provider session and the hash state, and draining
/// the bounded part buffer behind each newly forwarded part.</summary>
public sealed partial class UploadSessionService
{
    private const int CopyBufferSize = 81920;

    /// <summary>FS §6.2 <c>PUT /v1/uploads/{id}/parts/{n}</c>. Held under the per-upload lock end to end: the
    /// forward/buffer decision and the row write that follows it must be atomic against another part for the
    /// same upload.</summary>
    public async Task<PartOutcome> WritePartAsync(string uploadId, int partNumber, Stream content, long length, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);

        // The caller owns the request body; it is read here and never disposed.
        using var handle = await locks.AcquireAsync(uploadId, ct).ConfigureAwait(false);
        var row = await LoadValidatedAsync(uploadId, partNumber, length, ct).ConfigureAwait(false);
        return await WritePartUnderLockAsync(row, partNumber, content, length, ct).ConfigureAwait(false);
    }

    /// <summary>S3 <c>UploadPartCopy</c> (FS §14.2): a part whose content is <paramref name="length"/> bytes
    /// the caller opens — a <c>DownloadService</c> range of an existing object — rather than a request body.
    /// It is the SAME part write as the overload above, under the same per-upload lock: the forward / buffer /
    /// idempotent-resend decision, the ordered forwarding through the hash state and the bounded part buffer
    /// are all unchanged, so a copied part can never be hashed any other way (DS §6.2).
    ///
    /// <para><paramref name="openContent"/> is called only once the lock is held and the session and part
    /// have been validated: a part refused by that validation (an unknown or expired session, a bad part
    /// number or size) costs no provider read, and a source stream is never left open while this request
    /// waits behind another part of the same upload. The forward / buffer / resend decision comes AFTER the
    /// open, so the source is opened in two cases that do not store it: a resend of a part already received
    /// (forwarded or buffered) is read in full for the size and MD5 comparison, and a part ahead of
    /// <c>next_part</c> that the buffer budget cannot take has already been opened, though not read, when it
    /// is refused with <see cref="PartOutOfOrderException"/>. The stream it returns is disposed
    /// here.</para></summary>
    public async Task<PartOutcome> WritePartAsync(
        string uploadId,
        int partNumber,
        long length,
        Func<CancellationToken, Task<Stream>> openContent,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(openContent);

        using var handle = await locks.AcquireAsync(uploadId, ct).ConfigureAwait(false);
        var row = await LoadValidatedAsync(uploadId, partNumber, length, ct).ConfigureAwait(false);

        var content = await openContent(ct).ConfigureAwait(false);
        await using (content.ConfigureAwait(false))
        {
            return await WritePartUnderLockAsync(row, partNumber, content, length, ct).ConfigureAwait(false);
        }
    }

    private async Task<Upload> LoadValidatedAsync(string uploadId, int partNumber, long length, CancellationToken ct)
    {
        var row = await LoadAsync(uploadId, ct).ConfigureAwait(false);
        EnsureNotExpired(row);
        ValidatePartRequest(row, partNumber, length);
        return row;
    }

    /// <summary>The body of both <c>WritePartAsync</c> overloads; the caller holds the per-upload lock.</summary>
    private async Task<PartOutcome> WritePartUnderLockAsync(Upload row, int partNumber, Stream content, long length, CancellationToken ct)
    {
        if (partNumber == row.NextPart)
        {
            var md5 = await ForwardAsync(row, partNumber, content, length, ct).ConfigureAwait(false);
            await DrainBufferedAsync(row, ct).ConfigureAwait(false);
            return new PartOutcome(partNumber, Buffered: false, row.NextPart, row.BytesReceived, md5);
        }

        if (partNumber > row.NextPart)
        {
            // A part ahead of next_part may ALREADY be buffered, and FS §6.2's "already received" rule covers
            // a buffered part just as much as a forwarded one: it is in upload_parts, it counts against the
            // budget and it will be forwarded verbatim. So an identical resend is idempotent (and must not
            // rewrite the file or re-reserve the budget, which the persisted sum already counts) and different
            // bytes are rejected — the same comparison the below-next_part arm makes.
            var buffered = await FindPartAsync(row, partNumber, ct).ConfigureAwait(false);
            if (buffered is not null)
            {
                return await ResendOutcomeAsync(row, buffered, content, ct).ConfigureAwait(false);
            }

            return await BufferAsync(row, partNumber, content, length, ct).ConfigureAwait(false);
        }

        var stored = await FindPartAsync(row, partNumber, ct).ConfigureAwait(false)
            ?? throw new InvalidPartException($"Part {partNumber} is not part of upload '{row.Id}'.");

        return await ResendOutcomeAsync(row, stored, content, ct).ConfigureAwait(false);
    }

    private async Task<UploadPart?> FindPartAsync(Upload row, int partNumber, CancellationToken ct)
    {
        var parts = await uploads.GetPartsAsync(row.Id, ct).ConfigureAwait(false);
        return parts.FirstOrDefault(p => p.PartNumber == partNumber);
    }

    /// <summary>DS §6.2: a part number that is already in <c>upload_parts</c> — forwarded, or buffered ahead of
    /// the gap — has already been received. An identical resend (same size and MD5) is idempotent — clients
    /// retry after a dropped response — but different bytes are a client bug we cannot honour, because a
    /// forwarded part is already hashed and a buffered one is already accounted for.</summary>
    private async Task<PartOutcome> ResendOutcomeAsync(Upload row, UploadPart stored, Stream content, CancellationToken ct)
    {
        var partNumber = stored.PartNumber;
        var (size, md5) = await DrainAndHashAsync(content, ct).ConfigureAwait(false);

        if (size != stored.Size || !string.Equals(md5, stored.Md5, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidPartException($"Part {partNumber} was already received with different content.");
        }

        // A client retrying a part it already sent is still making progress, so the session's clock is
        // pushed out here the same way a forwarded or buffered part pushes it (DS §6.2 expiry).
        var now = clock.UtcNow;
        row.LastActivityAt = now;
        row.ExpiresAt = now + settings.Current.Upload.SessionTtl;
        await uploads.UpdateAsync(row, ct).ConfigureAwait(false);

        return new PartOutcome(partNumber, Buffered: !IsForwarded(stored), row.NextPart, row.BytesReceived, stored.Md5);
    }

    /// <summary>Forwards one part to the provider through the running hash state (DS §6.2), then persists —
    /// in ONE transaction — the part row, the advanced <c>next_part</c>/<c>bytes_received</c>/<c>hash_state</c>
    /// and the re-serialised provider session. No adapter call happens inside that transaction. Returns the
    /// part's MD5 as lower-case hex — the value recorded in <c>upload_parts.md5</c>, which is the S3 part
    /// ETag.</summary>
    private async Task<string> ForwardAsync(Upload row, int partNumber, Stream content, long length, CancellationToken ct)
    {
        var partition = await LoadPartitionAsync(row, ct).ConfigureAwait(false);
        var adapter = await adapters.GetAsync(partition, ct).ConfigureAwait(false);

        var state = HashState.Import(row.HashState);
        var partMd5 = new IncrementalMd5();

        string sessionJson;
        long written;

        try
        {
            var session = await ResumeAsync(row, adapter, ct).ConfigureAwait(false);
            await using (session.ConfigureAwait(false))
            {
                // The per-part MD5 observes exactly the bytes the whole-object hash state sees, so the
                // composite ETag and the blob hash can never disagree about what was forwarded.
                var hashing = new HashStateStream(new Md5ObservingStream(content, partMd5), state);
                var result = await session.WritePartAsync(partNumber, hashing, length, ct).ConfigureAwait(false);
                written = result.Size;
                sessionJson = session.Serialize();
            }
        }
        catch (StorageSessionLostException ex)
        {
            // The provider has forgotten the session — on rehydration or on the part write itself. Nothing
            // below has run, so the index still describes a session that can never be finished: tear it down
            // and tell the client to start again (410, DS §6.2).
            throw await AbandonSessionLostAsync(row, adapter, ex).ConfigureAwait(false);
        }

        var md5Hex = Convert.ToHexStringLower(partMd5.Finish());
        var now = clock.UtcNow;
        var ttl = settings.Current.Upload.SessionTtl;

        await uow.RunInTransactionAsync(
            async innerCt =>
            {
                await uploads.UpsertPartAsync(
                    new UploadPart
                    {
                        UploadId = row.Id,
                        PartNumber = partNumber,
                        Size = written,
                        Md5 = md5Hex,
                        Status = StatusForwarded,
                        BufferFile = null,
                    },
                    innerCt).ConfigureAwait(false);

                row.NextPart = partNumber + 1;
                row.BytesReceived += written;
                row.HashState = state.Export();
                row.ProviderSessionJson = sessionJson;
                row.LastActivityAt = now;
                row.ExpiresAt = now + ttl;
                await uploads.UpdateAsync(row, innerCt).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        // Counted here, once the part is at the provider and recorded — not when it arrived: a part that
        // was buffered ahead of the gap reaches the partition (and this line) only when it is drained, and
        // an idempotent resend never gets this far (DS §13).
        _metrics.TransferBytes(PspsMetricValues.In, partition.Name, written);

        return md5Hex;
    }

    /// <summary>DS §6.2 "drain buffer": after a part is forwarded, forward every consecutive buffered part
    /// sitting behind it, in order, deleting each buffer file as it goes.</summary>
    private async Task DrainBufferedAsync(Upload row, CancellationToken ct)
    {
        while (true)
        {
            var parts = await uploads.GetPartsAsync(row.Id, ct).ConfigureAwait(false);
            var next = parts.FirstOrDefault(p => p.PartNumber == row.NextPart && !IsForwarded(p));
            if (next is null)
            {
                return;
            }

            var file = next.BufferFile ?? partBuffer.PathFor(row.Id, next.PartNumber);
            var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using (stream.ConfigureAwait(false))
            {
                await ForwardAsync(row, next.PartNumber, stream, next.Size, ct).ConfigureAwait(false);
            }

            partBuffer.DeletePartFile(row.Id, next.PartNumber);
        }
    }

    /// <summary>DS §6.3: a part that arrived ahead of <c>next_part</c> goes to the bounded disk buffer, or is
    /// refused with the part number the client should send instead when the budget cannot take it (which
    /// includes <c>upload.partBufferBytes = 0</c>, i.e. strict ordering).</summary>
    private async Task<PartOutcome> BufferAsync(Upload row, int partNumber, Stream content, long length, CancellationToken ct)
    {
        if (!await partBuffer.TryReserveAsync(length, ct).ConfigureAwait(false))
        {
            throw new PartOutOfOrderException(row.NextPart);
        }

        var md5 = new IncrementalMd5();
        long written = 0;
        string md5Hex;

        // Until the part is handed to RecordBufferedAsync the reservation is ours to give back; from then on
        // that call releases it, on success and failure alike.
        var handedOver = false;
        try
        {
            // Inside the try: creating the directory can fail (a full or read-only disk), and the reserved
            // budget must go back even then — otherwise every such failure permanently shrinks the buffer.
            var file = partBuffer.CreatePathFor(row.Id, partNumber);
            var target = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous);
            await using (target.ConfigureAwait(false))
            {
                var buffer = new byte[CopyBufferSize];
                int read;
                while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    md5.Append(buffer.AsSpan(0, read));
                    await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    written += read;
                }
            }

            if (written != length)
            {
                throw new ValidationException("Request body length does not match Content-Length.");
            }

            md5Hex = Convert.ToHexStringLower(md5.Finish());

            // The row write and the release happen together under the part buffer's budget gate, so the
            // persisted `upload_parts` sum takes over from the in-memory reservation with no moment in which
            // a reader (the psps_part_buffer_bytes gauge, a concurrent reservation) counts the part twice.
            handedOver = true;
            await partBuffer.RecordBufferedAsync(
                length,
                async token =>
                {
                    var now = clock.UtcNow;
                    await uploads.UpsertPartAsync(
                        new UploadPart
                        {
                            UploadId = row.Id,
                            PartNumber = partNumber,
                            Size = written,
                            Md5 = md5Hex,
                            Status = StatusBuffered,
                            BufferFile = file,
                        },
                        token).ConfigureAwait(false);

                    row.LastActivityAt = now;
                    row.ExpiresAt = now + settings.Current.Upload.SessionTtl;
                    await uploads.UpdateAsync(row, token).ConfigureAwait(false);
                },
                ct).ConfigureAwait(false);
        }
        catch
        {
            partBuffer.DeletePartFile(row.Id, partNumber);
            throw;
        }
        finally
        {
            // On a failure before the hand-over there is nothing left on disk to account for.
            if (!handedOver)
            {
                partBuffer.Release(length);
            }
        }

        log.LogDebug("Buffered out-of-order part {PartNumber} of upload {UploadId} ({Bytes} bytes)", partNumber, row.Id, written);
        return new PartOutcome(partNumber, Buffered: true, row.NextPart, row.BytesReceived, md5Hex);
    }

    /// <summary>Part-number and part-size rules (DS §6.2), by session kind. A REST session has a fixed
    /// <c>part_size</c>: every part but the last is exactly that long — with a declared total size the last
    /// part number and its exact length are known; with an unknown size a short part simply ends the object,
    /// so nothing may follow it. An S3 session has no fixed part size at all and follows S3's own rules
    /// instead (<see cref="ValidateS3PartRequest"/>).</summary>
    private static void ValidatePartRequest(Upload row, int partNumber, long length)
    {
        if (partNumber < 1)
        {
            throw new ValidationException("Part numbers start at 1.");
        }

        if (length < 0)
        {
            throw new ValidationException("Part length must not be negative.");
        }

        if (IsS3(row))
        {
            ValidateS3PartRequest(partNumber, length);
            return;
        }

        var partSize = row.PartSize;

        if (row.DeclaredSize is { } declared)
        {
            var lastPart = declared == 0 ? 1 : (int)((declared + partSize - 1) / partSize);
            if (partNumber > lastPart)
            {
                throw new ValidationException($"Part {partNumber} is beyond the declared size of this upload.");
            }

            var expected = partNumber == lastPart ? declared - ((long)(lastPart - 1) * partSize) : partSize;
            if (length != expected)
            {
                throw new ValidationException($"part size: part {partNumber} must be exactly {expected} bytes.");
            }

            return;
        }

        if (length > partSize)
        {
            throw new ValidationException($"part size: a part must not exceed {partSize} bytes.");
        }

        // Unknown total size: a short part is the last one, so anything after it is a client error.
        if (partNumber > row.NextPart - 1 && row.BytesReceived % partSize != 0)
        {
            throw new ValidationException("part size: a short part ends the upload; no further parts are accepted.");
        }
    }

    /// <summary>Reads a resent part to EOF, returning its length and MD5 so it can be compared with what was
    /// already stored. The body has to be consumed either way — leaving it unread would desynchronise the
    /// connection.</summary>
    private static async Task<(long Size, string Md5)> DrainAndHashAsync(Stream content, CancellationToken ct)
    {
        var md5 = new IncrementalMd5();
        var buffer = new byte[CopyBufferSize];
        long size = 0;
        int read;

        while ((read = await content.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
        {
            md5.Append(buffer.AsSpan(0, read));
            size += read;
        }

        return (size, Convert.ToHexStringLower(md5.Finish()));
    }
}

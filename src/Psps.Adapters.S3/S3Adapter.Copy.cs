using Amazon.S3;
using Amazon.S3.Model;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.S3;

/// <summary>Server-side move and copy (DS §7.2). S3 has no rename, so a move is a copy followed by
/// deleting the source — one of the delete paths FS §7 allows. Objects up to 5 GiB go with a single
/// <c>CopyObject</c>; bigger ones are copied range by range with <c>UploadPartCopy</c>, so no bytes ever
/// travel through this process.</summary>
internal sealed partial class S3Adapter
{
    /// <summary>A move is the copy below plus a delete of the source, so it reports exactly what the copy
    /// reported: the destination object is the one the copy wrote, and its ETag is the copy's
    /// (<see cref="IStorageAdapter.MoveAsync"/>). No extra HEAD — the hash falls out of the response the
    /// transfer already got back.</summary>
    public async Task<TransferResult> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var sourceKey = S3Keys.FromRef(@ref);
        var destinationKey = Key(to);

        if (string.Equals(sourceKey, destinationKey, StringComparison.Ordinal))
        {
            // Moving an object onto itself: a copy+delete here would destroy it, and nothing was rewritten,
            // so there is no new provider hash to report either.
            return new TransferResult(@ref);
        }

        var moved = await CopyAsync(@ref, to, ct).ConfigureAwait(false);

        await _pipeline.ExecuteAsync(
            token => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = sourceKey }, token),
            retry: true,
            "delete moved object",
            ct).ConfigureAwait(false);

        return moved;
    }

    /// <summary>The destination object is written afresh by S3, so its ETag — and therefore its provider
    /// hash — is not necessarily the source's: a <c>CopyObject</c> of a multipart object produces a
    /// single-part object whose ETag is a plain MD5, and a multipart copy produces a new composite. The
    /// response of the copy itself carries that ETag, so it is reported back to Core without a second
    /// request.</summary>
    public async Task<TransferResult> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var sourceKey = S3Keys.FromRef(@ref);
        var destinationKey = Key(to);

        // Also the existence check: a missing source is a StorageNotFoundException from here rather than
        // a confusing failure half-way through a multipart copy.
        var head = await _pipeline.ExecuteAsync(
            token => _client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = _bucket, Key = sourceKey }, token),
            retry: true,
            "stat copy source",
            ct).ConfigureAwait(false);

        if (head.ContentLength <= _limits.SingleRequestMax)
        {
            var request = new CopyObjectRequest
            {
                SourceBucket = _bucket,
                SourceKey = sourceKey,
                DestinationBucket = _bucket,
                DestinationKey = destinationKey,
                MetadataDirective = S3MetadataDirective.COPY,
                StorageClass = ToStorageClass(_storageClass),
            };

            var copied = await _pipeline
                .ExecuteAsync(token => _client.CopyObjectAsync(request, token), retry: true, "copy object", ct)
                .ConfigureAwait(false);

            return Transfer(destinationKey, copied.ETag);
        }

        var completed = await CopyMultipartAsync(sourceKey, destinationKey, head, ct).ConfigureAwait(false);
        return Transfer(destinationKey, completed.ETag);
    }

    /// <summary>Classifies the ETag the copy answered with, exactly as <see cref="StatAsync"/> classifies
    /// the one <c>HeadObject</c> answers with: an ETag of an unrecognised shape (SSE-KMS, a provider that
    /// does not use MD5) is reported as no hash at all rather than a hash of unknown kind
    /// (ADR-0016).</summary>
    private static TransferResult Transfer(string destinationKey, string? etag)
    {
        var (hash, kind) = etag is null ? (null, null) : ClassifyETag(S3UploadSession.Unquote(etag));
        return new TransferResult(S3Keys.ToRef(destinationKey), hash, kind);
    }

    /// <summary><c>UploadPartCopy</c> copies bytes and nothing else, so the destination's content type and
    /// user metadata are whatever the <c>CreateMultipartUpload</c> that opened it declared — unlike the
    /// single-request branch, where <c>MetadataDirective = COPY</c> carries them across. They are taken
    /// from the source's HEAD, which <see cref="CopyAsync"/> already has in hand: without this the copy
    /// would silently drop them and leave an object no other S3 tool reads correctly (ADR-0002).</summary>
    private async Task<CompleteMultipartUploadResponse> CopyMultipartAsync(string sourceKey, string destinationKey, GetObjectMetadataResponse source, CancellationToken ct)
    {
        var size = source.ContentLength;

        var initiateRequest = new InitiateMultipartUploadRequest
        {
            BucketName = _bucket,
            Key = destinationKey,
            StorageClass = ToStorageClass(_storageClass),
            ContentType = source.Headers.ContentType,
        };

        foreach (var name in source.Metadata.Keys)
        {
            initiateRequest.Metadata[name] = source.Metadata[name];
        }

        var initiate = await _pipeline.ExecuteAsync(
            token => _client.InitiateMultipartUploadAsync(initiateRequest, token),
            retry: true,
            "initiate copy",
            ct).ConfigureAwait(false);

        try
        {
            var partETags = new List<PartETag>();
            long position = 0;
            var partNumber = 1;

            while (position < size)
            {
                var lastByte = Math.Min(position + _limits.CopyPartSize, size) - 1;
                var request = new CopyPartRequest
                {
                    SourceBucket = _bucket,
                    SourceKey = sourceKey,
                    DestinationBucket = _bucket,
                    DestinationKey = destinationKey,
                    UploadId = initiate.UploadId,
                    PartNumber = partNumber,
                    FirstByte = position,
                    LastByte = lastByte,
                };

                var part = await _pipeline
                    .ExecuteAsync(token => _client.CopyPartAsync(request, token), retry: true, "copy part", ct)
                    .ConfigureAwait(false);

                partETags.Add(new PartETag(partNumber, part.ETag));
                partNumber++;
                position = lastByte + 1;
            }

            return await _pipeline.ExecuteAsync(
                token => _client.CompleteMultipartUploadAsync(
                    new CompleteMultipartUploadRequest
                    {
                        BucketName = _bucket,
                        Key = destinationKey,
                        UploadId = initiate.UploadId,
                        PartETags = partETags,
                    },
                    token),
                retry: true,
                "complete copy",
                ct).ConfigureAwait(false);
        }
        catch
        {
            await AbortQuietlyAsync(token => AbortCopyAsync(destinationKey, initiate.UploadId, token)).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AbortCopyAsync(string key, string uploadId, CancellationToken ct)
    {
        await _pipeline.ExecuteAsync(
            token => _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = uploadId }, token),
            retry: false,
            "abort copy",
            ct).ConfigureAwait(false);
    }
}

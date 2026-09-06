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
    public async Task<ProviderRef> MoveAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
    {
        var sourceKey = S3Keys.FromRef(@ref);
        var destinationKey = Key(to);

        if (string.Equals(sourceKey, destinationKey, StringComparison.Ordinal))
        {
            return @ref; // moving an object onto itself: a copy+delete here would destroy it.
        }

        var moved = await CopyAsync(@ref, to, ct).ConfigureAwait(false);

        await _pipeline.ExecuteAsync(
            token => _client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = _bucket, Key = sourceKey }, token),
            retry: true,
            "delete moved object",
            ct).ConfigureAwait(false);

        return moved;
    }

    public async Task<ProviderRef> CopyAsync(ProviderRef @ref, ProviderPath to, CancellationToken ct)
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

            await _pipeline
                .ExecuteAsync(token => _client.CopyObjectAsync(request, token), retry: true, "copy object", ct)
                .ConfigureAwait(false);

            return S3Keys.ToRef(destinationKey);
        }

        await CopyMultipartAsync(sourceKey, destinationKey, head.ContentLength, ct).ConfigureAwait(false);
        return S3Keys.ToRef(destinationKey);
    }

    private async Task CopyMultipartAsync(string sourceKey, string destinationKey, long size, CancellationToken ct)
    {
        var initiate = await _pipeline.ExecuteAsync(
            token => _client.InitiateMultipartUploadAsync(
                new InitiateMultipartUploadRequest { BucketName = _bucket, Key = destinationKey, StorageClass = ToStorageClass(_storageClass) },
                token),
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

            await _pipeline.ExecuteAsync(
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
            await AbortQuietlyAsync(destinationKey, initiate.UploadId).ConfigureAwait(false);
            throw;
        }
    }

    private async Task AbortQuietlyAsync(string key, string uploadId)
    {
        try
        {
            await _pipeline.ExecuteAsync(
                token => _client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest { BucketName = _bucket, Key = key, UploadId = uploadId }, token),
                retry: false,
                "abort copy",
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (StorageException)
        {
            // The failed copy leaves at most an incomplete multipart upload, which the bucket's lifecycle
            // rules clean up; never mask the original failure with this one.
        }
    }
}

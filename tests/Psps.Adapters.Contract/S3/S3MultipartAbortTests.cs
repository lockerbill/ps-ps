using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;
using FluentAssertions;
using NSubstitute;
using Psps.Adapters.S3;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Contract.S3;

/// <summary>What the internal multipart <c>PutAsync</c> does when the cleanup fails too, against a fake
/// <see cref="IAmazonS3"/>: a provider that refuses the <c>AbortMultipartUpload</c> cannot be reproduced
/// against a real MinIO, and it is exactly the case where the wrong answer is easy — reporting the abort's
/// failure instead of the one the caller actually hit.</summary>
public sealed class S3MultipartAbortTests
{
    /// <summary>Bytes, not mebibytes: nothing here goes near a network, and 12 bytes in 4-byte parts is the
    /// same three-part shape as the MinIO-backed facts.</summary>
    private static readonly S3Limits TinyLimits = new(SingleRequestMax: 8, InternalPartSize: 4, CopyPartSize: 4, MinPartSize: 4);

    [Fact]
    public async Task A_content_fault_still_propagates_when_the_abort_fails_too()
    {
        var client = Substitute.For<IAmazonS3>();

        client.InitiateMultipartUploadAsync(Arg.Any<InitiateMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new InitiateMultipartUploadResponse { UploadId = "u-1" }));

        client.UploadPartAsync(Arg.Any<UploadPartRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<UploadPartResponse>>(call => UploadPartAsync(call.Arg<UploadPartRequest>()));

        // The cleanup itself fails, and a 503 is the shape that hurts: it maps to a retryable
        // StorageRateLimitedException, which is the last thing the caller should be told about its own
        // broken content stream.
        var abortFailure = S3ErrorMappingTests.S3Failure("SlowDown", 503);
        client.AbortMultipartUploadAsync(Arg.Any<AbortMultipartUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns<Task<AbortMultipartUploadResponse>>(_ => throw abortFailure);

        var adapter = S3ErrorMappingTests.Adapter(client, limits: TinyLimits);

        // 12 bytes declared, faulting at byte 6 — inside part 2, with part 1 already at the provider.
        using var content = new FaultingStream(length: 12, faultAt: 6);

        var act = async () => await adapter.PutAsync(
            ProviderPath.Parse("dir/big.bin"), content, 12, new PutOptions(), CancellationToken.None);

        (await act.Should().ThrowAsync<ContentFaultException>("a content-stream fault is the caller's error"))
            .Which.Should().BeSameAs(content.Fault);

        await client.Received(1).AbortMultipartUploadAsync(
            Arg.Is<AbortMultipartUploadRequest>(r => r.UploadId == "u-1"), Arg.Any<CancellationToken>());

        await client.DidNotReceive().CompleteMultipartUploadAsync(
            Arg.Any<CompleteMultipartUploadRequest>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Reads the request body the way the SDK does — which is what lets a fault in the caller's
    /// content stream surface from inside <c>UploadPart</c> — and answers with the part's real MD5, since
    /// the session checks the returned ETag against the bytes it forwarded.</summary>
    private static async Task<UploadPartResponse> UploadPartAsync(UploadPartRequest request)
    {
        using var buffer = new MemoryStream();
        await request.InputStream.CopyToAsync(buffer);

        return new UploadPartResponse
        {
            PartNumber = request.PartNumber,
            ETag = $"\"{Convert.ToHexStringLower(MD5.HashData(buffer.ToArray()))}\"",
        };
    }

    /// <summary>The kind of exception a caller's content stream throws — a client disconnect, say. Distinct
    /// so the test can prove the very instance came back out of <c>PutAsync</c>.</summary>
    private sealed class ContentFaultException(string message) : Exception(message);

    /// <summary>A forward-only content stream that hands out bytes up to <paramref name="faultAt"/> and then
    /// throws, mid-part.</summary>
    private sealed class FaultingStream(int length, int faultAt) : Stream
    {
        private int _position;

        public ContentFaultException Fault { get; } = new("the caller's content stream failed");

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Read(buffer.AsSpan(offset, count));
        }

        public override int Read(Span<byte> buffer)
        {
            if (_position >= faultAt)
            {
                throw Fault;
            }

            var toRead = Math.Min(buffer.Length, Math.Min(faultAt, length) - _position);
            for (var i = 0; i < toRead; i++)
            {
                buffer[i] = (byte)(_position + i);
            }

            _position += toRead;
            return toRead;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            return Task.FromResult(Read(buffer.AsSpan(offset, count)));
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

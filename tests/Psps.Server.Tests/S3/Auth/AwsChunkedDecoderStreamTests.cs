using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3.Auth;

/// <summary>DS §9.3 aws-chunked decoding. Every body here is built by <see cref="Encoder"/>, the mirror image
/// of the decoder: it doubles as documentation of the framing
/// (<c>&lt;hex-size&gt;[;chunk-signature=&lt;64 hex&gt;]\r\n&lt;bytes&gt;\r\n</c>, a zero chunk, then the
/// trailer lines and a blank line).</summary>
public sealed class AwsChunkedDecoderStreamTests
{
    private const string Secret = "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY";
    private const string Scope = "20130524/us-east-1/s3/aws4_request";
    private const string Timestamp = "20130524T000000Z";
    private const string SeedSignature = "4f232c4386841ef735655705268965c44a0e4690baa4adea153f7db9fa80a0a9";

    private static readonly byte[] SigningKey =
        SigV4Canonical.SigningKey(Secret, "20130524", "us-east-1", "s3");

    /// <summary>The encoder side of the same framing, so a test can produce exactly what an AWS SDK would.</summary>
    private sealed class Encoder(bool signed)
    {
        private readonly MemoryStream _output = new();
        private string _previous = SeedSignature;

        public void WriteChunk(byte[] data)
        {
            var header = data.Length.ToString("x", CultureInfo.InvariantCulture);
            if (signed)
            {
                _previous = ChunkSignature(_previous, data);
                header += ";chunk-signature=" + _previous;
            }

            Write(header + "\r\n");
            _output.Write(data);
            Write("\r\n");
        }

        public void Finish(IReadOnlyList<KeyValuePair<string, string>>? trailers = null)
        {
            var header = "0";
            if (signed)
            {
                _previous = ChunkSignature(_previous, []);
                header += ";chunk-signature=" + _previous;
            }

            Write(header + "\r\n");

            var canonical = new StringBuilder();
            foreach (var (name, value) in trailers ?? [])
            {
                Write($"{name}:{value}\r\n");
                canonical.Append(name).Append(':').Append(value).Append('\n');
            }

            if (signed && trailers is { Count: > 0 })
            {
                var stringToSign = string.Join(
                    '\n',
                    "AWS4-HMAC-SHA256-TRAILER",
                    Timestamp,
                    Scope,
                    _previous,
                    SigV4Canonical.Sha256Hex(Encoding.UTF8.GetBytes(canonical.ToString())));
                Write("x-amz-trailer-signature:" + SigV4Signer.SignWithKey(SigningKey, stringToSign) + "\r\n");
            }

            Write("\r\n");
        }

        public byte[] ToArray() => _output.ToArray();

        private static string ChunkSignature(string previous, byte[] data)
        {
            var stringToSign = string.Join(
                '\n',
                "AWS4-HMAC-SHA256-PAYLOAD",
                Timestamp,
                Scope,
                previous,
                SigV4Canonical.Sha256Hex(ReadOnlySpan<byte>.Empty),
                SigV4Canonical.Sha256Hex(data));
            return SigV4Signer.SignWithKey(SigningKey, stringToSign);
        }

        private void Write(string text) => _output.Write(Encoding.ASCII.GetBytes(text));
    }

    private static AwsChunkedOptions SignedOptions(long decodedLength, string? trailerHeader = null) =>
        new(
            SignedChunks: true,
            ExpectTrailer: trailerHeader is not null,
            SigningKey: SigningKey,
            Scope: Scope,
            Timestamp: Timestamp,
            SeedSignature: SeedSignature,
            TrailerHeaderName: trailerHeader,
            DecodedContentLength: decodedLength);

    private static AwsChunkedOptions UnsignedOptions(long decodedLength, string? trailerHeader) =>
        new(
            SignedChunks: false,
            ExpectTrailer: trailerHeader is not null,
            SigningKey: null,
            Scope: null,
            Timestamp: null,
            SeedSignature: null,
            TrailerHeaderName: trailerHeader,
            DecodedContentLength: decodedLength);

    private static async Task<byte[]> ReadAllAsync(Stream stream, int readSize, CancellationToken ct)
    {
        var output = new MemoryStream();
        var buffer = new byte[readSize];
        int read;
        while ((read = await stream.ReadAsync(buffer.AsMemory(0, readSize), ct)) > 0)
        {
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    /// <summary>An S3 CRC checksum travels as the four big-endian bytes of the digest, base64 encoded.</summary>
    private static string BigEndianBase64(uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return Convert.ToBase64String(bytes);
    }

    private static byte[] Pattern(int length, byte seed)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(seed + i);
        }

        return data;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(65536)]
    public async Task Signed_chunks_decode_to_the_plaintext_and_stop_at_the_terminator(int readSize)
    {
        byte[][] chunks = [Pattern(10, 1), Pattern(70_000, 40), Pattern(3, 200)];
        var plaintext = chunks.SelectMany(c => c).ToArray();

        var encoder = new Encoder(signed: true);
        foreach (var chunk in chunks)
        {
            encoder.WriteChunk(chunk);
        }

        encoder.Finish();
        var body = encoder.ToArray();

        // Sentinel bytes past the terminator: the decoder must not touch them.
        var inner = new MemoryStream([.. body, .. Pattern(16, 99)]);
        await using var decoder = new AwsChunkedDecoderStream(inner, SignedOptions(plaintext.Length));

        var decoded = await ReadAllAsync(decoder, readSize, TestContext.Current.CancellationToken);

        decoded.Should().Equal(plaintext);
        inner.Position.Should().Be(body.Length);
        decoder.Trailers.Should().BeEmpty();
    }

    [Fact]
    public async Task A_tampered_chunk_byte_fails_the_chunk_signature()
    {
        var encoder = new Encoder(signed: true);
        var data = Pattern(64, 1);
        encoder.WriteChunk(data);
        encoder.Finish();
        var body = encoder.ToArray();

        // Flip a byte inside the first chunk's data, just past its "40;chunk-signature=<64 hex>\r\n" header.
        body[Array.IndexOf(body, (byte)'\n') + 6] ^= 0xFF;

        await using var decoder = new AwsChunkedDecoderStream(new MemoryStream(body), SignedOptions(data.Length));

        var act = async () => await ReadAllAsync(decoder, 8, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<S3ProtocolException>()).Which.Code.Should().Be("InvalidChunkSignature");
    }

    [Fact]
    public async Task An_unsigned_body_with_a_correct_crc32_trailer_decodes_and_exposes_the_trailer()
    {
        var data = Pattern(5000, 3);
        var crc32 = BigEndianBase64(S3Checksums.Crc32(data));

        var encoder = new Encoder(signed: false);
        encoder.WriteChunk(data);
        encoder.Finish([new("x-amz-checksum-crc32", crc32)]);

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()),
            UnsignedOptions(data.Length, "x-amz-checksum-crc32"));

        var decoded = await ReadAllAsync(decoder, 512, TestContext.Current.CancellationToken);

        decoded.Should().Equal(data);
        decoder.Trailers["x-amz-checksum-crc32"].Should().Be(crc32);
    }

    [Fact]
    public async Task An_unsigned_body_with_a_wrong_crc32_trailer_fails_with_BadDigest()
    {
        var data = Pattern(5000, 3);

        var encoder = new Encoder(signed: false);
        encoder.WriteChunk(data);
        encoder.Finish([new("x-amz-checksum-crc32", Convert.ToBase64String([1, 2, 3, 4]))]);

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()),
            UnsignedOptions(data.Length, "x-amz-checksum-crc32"));

        var act = async () => await ReadAllAsync(decoder, 512, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<S3ProtocolException>()).Which.Code.Should().Be("BadDigest");
    }

    [Fact]
    public async Task A_sha256_trailer_is_verified_over_the_decoded_bytes()
    {
        var data = Pattern(1234, 7);
        var sha256 = Convert.ToBase64String(SHA256.HashData(data));

        var encoder = new Encoder(signed: false);
        encoder.WriteChunk(data);
        encoder.Finish([new("x-amz-checksum-sha256", sha256)]);

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()),
            UnsignedOptions(data.Length, "x-amz-checksum-sha256"));

        var decoded = await ReadAllAsync(decoder, 100, TestContext.Current.CancellationToken);

        decoded.Should().Equal(data);
        decoder.Trailers["x-amz-checksum-sha256"].Should().Be(sha256);
    }

    [Fact]
    public async Task A_signed_body_with_a_trailer_verifies_the_trailer_signature()
    {
        var data = Pattern(200, 11);
        var crc32c = BigEndianBase64(S3Checksums.Crc32C(data));

        var encoder = new Encoder(signed: true);
        encoder.WriteChunk(data);
        encoder.Finish([new("x-amz-checksum-crc32c", crc32c)]);

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()),
            SignedOptions(data.Length, "x-amz-checksum-crc32c"));

        var decoded = await ReadAllAsync(decoder, 64, TestContext.Current.CancellationToken);

        decoded.Should().Equal(data);
        decoder.Trailers["x-amz-checksum-crc32c"].Should().Be(crc32c);
    }

    [Fact]
    public async Task A_truncated_body_fails_with_IncompleteBody()
    {
        var data = Pattern(500, 2);
        var encoder = new Encoder(signed: true);
        encoder.WriteChunk(data);
        encoder.Finish();
        var body = encoder.ToArray();

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(body[..(body.Length - 40)]), SignedOptions(data.Length));

        var act = async () => await ReadAllAsync(decoder, 64, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<S3ProtocolException>()).Which.Code.Should().Be("IncompleteBody");
    }

    [Fact]
    public async Task A_decoded_length_that_does_not_match_fails_with_IncompleteBody_at_the_end()
    {
        var data = Pattern(500, 2);
        var encoder = new Encoder(signed: true);
        encoder.WriteChunk(data);
        encoder.Finish();

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()), SignedOptions(data.Length + 1));

        var act = async () => await ReadAllAsync(decoder, 64, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<S3ProtocolException>()).Which.Code.Should().Be("IncompleteBody");
    }

    [Fact]
    public async Task Uppercase_hex_in_a_chunk_size_line_is_accepted()
    {
        var data = Pattern(0x2B, 5);
        var body = Encoding.ASCII.GetBytes("2B\r\n").Concat(data).Concat(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n")).ToArray();

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(body), UnsignedOptions(data.Length, trailerHeader: null));

        var decoded = await ReadAllAsync(decoder, 16, TestContext.Current.CancellationToken);

        decoded.Should().Equal(data);
    }

    [Fact]
    public async Task A_chunk_without_a_signature_in_signed_mode_fails_with_IncompleteBody()
    {
        var data = Pattern(4, 1);
        var body = Encoding.ASCII.GetBytes("4\r\n").Concat(data).Concat(Encoding.ASCII.GetBytes("\r\n0\r\n\r\n")).ToArray();

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(body), SignedOptions(data.Length));

        var act = async () => await ReadAllAsync(decoder, 16, TestContext.Current.CancellationToken);

        (await act.Should().ThrowAsync<S3ProtocolException>()).Which.Code.Should().Be("IncompleteBody");
    }

    [Fact]
    public async Task An_empty_body_is_a_single_zero_chunk()
    {
        var encoder = new Encoder(signed: true);
        encoder.Finish();

        await using var decoder = new AwsChunkedDecoderStream(
            new MemoryStream(encoder.ToArray()), SignedOptions(0));

        var decoded = await ReadAllAsync(decoder, 64, TestContext.Current.CancellationToken);

        decoded.Should().BeEmpty();
    }

    [Fact]
    public void The_stream_is_read_only_and_not_seekable()
    {
        using var decoder = new AwsChunkedDecoderStream(new MemoryStream(), SignedOptions(0));

        decoder.CanRead.Should().BeTrue();
        decoder.CanSeek.Should().BeFalse();
        decoder.CanWrite.Should().BeFalse();
    }
}

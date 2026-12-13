using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Psps.Server.Api.S3.Auth;

/// <summary>Decodes an <c>aws-chunked</c> request body (DS §9.3) as it is read: framing
/// <c>&lt;hex-size&gt;[;chunk-signature=&lt;64 hex&gt;]\r\n&lt;bytes&gt;\r\n</c>, a zero chunk, then optional
/// trailer lines and a blank line. Read-only, forward-only, not seekable.
///
/// Nothing is buffered but one chunk header line: chunk bytes are read straight into the caller's buffer and
/// hashed as they pass, so a 5 GiB upload costs a few hundred bytes of memory here. Header and trailer lines
/// are read a byte at a time, which is what lets the stream stop exactly on the terminating CRLF instead of
/// swallowing whatever follows the body.</summary>
public sealed class AwsChunkedDecoderStream(Stream inner, AwsChunkedOptions options) : Stream
{
    private const int MaxLineLength = 8192;

    /// <summary>S3 sends a single checksum trailer; these caps stop a hostile client from streaming trailer
    /// lines at us forever, since they are the one part of the body we do have to hold in memory.</summary>
    private const int MaxTrailerLines = 4;
    private const int MaxTrailerBytes = 16 * 1024;

    private const string ChunkSignatureParameter = "chunk-signature=";
    private const string TrailerSignatureName = "x-amz-trailer-signature";
    private const string ChunkStringToSignPrefix = "AWS4-HMAC-SHA256-PAYLOAD";
    private const string TrailerStringToSignPrefix = "AWS4-HMAC-SHA256-TRAILER";

    private static readonly string EmptySha256 = SigV4Canonical.Sha256Hex(ReadOnlySpan<byte>.Empty);

    private readonly Stream _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    private readonly AwsChunkedOptions _options = Validate(options);
    private readonly Dictionary<string, string> _trailers = new(StringComparer.OrdinalIgnoreCase);
    private readonly IS3ChecksumHasher? _checksum = CreateChecksumHasher(options);
    private readonly IncrementalHash? _chunkHash =
        options.SignedChunks ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
    private readonly byte[] _lineBuffer = new byte[MaxLineLength];
    private readonly byte[] _scratch = new byte[2];

    private string _previousSignature = options.SeedSignature ?? string.Empty;
    private string? _chunkSignature;
    private long _chunkRemaining;
    private long _decoded;
    private bool _finished;

    /// <summary>Trailer headers as sent, lowercased, available once the stream has reached its end.</summary>
    public IReadOnlyDictionary<string, string> Trailers => _trailers;

    /// <summary>Decoded bytes seen so far.</summary>
    public long DecodedLength => _decoded;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (_finished || buffer.IsEmpty)
        {
            return 0;
        }

        if (_chunkRemaining == 0)
        {
            await BeginChunkAsync(ct).ConfigureAwait(false);
            if (_finished)
            {
                return 0;
            }
        }

        var wanted = (int)Math.Min(buffer.Length, _chunkRemaining);
        var read = await _inner.ReadAsync(buffer[..wanted], ct).ConfigureAwait(false);
        if (read == 0)
        {
            throw Incomplete("The request body ended in the middle of a chunk.");
        }

        var span = buffer.Span[..read];
        _chunkHash?.AppendData(span);
        _checksum?.Append(span);
        _chunkRemaining -= read;
        _decoded += read;

        if (_chunkRemaining == 0)
        {
            await ExpectCrlfAsync(ct).ConfigureAwait(false);
            VerifyChunkSignature();
        }

        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        return ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
    }

    /// <summary>Not supported: the decoder is async-only, because sync-over-async on a request body is how a
    /// server deadlocks itself.</summary>
    public override int Read(byte[] buffer, int offset, int count) =>
        throw new NotSupportedException("AwsChunkedDecoderStream must be read asynchronously.");

    public override void Flush()
    {
        // Read-only stream; nothing to flush.
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _chunkHash?.Dispose();
            _checksum?.Dispose();
        }

        // The inner stream is the request body and belongs to the host.
        base.Dispose(disposing);
    }

    private static AwsChunkedOptions Validate(AwsChunkedOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.SignedChunks &&
            (options.SigningKey is null || options.Scope is null ||
             options.Timestamp is null || options.SeedSignature is null))
        {
            throw new ArgumentException(
                "Signed aws-chunked decoding needs a signing key, scope, timestamp and seed signature.",
                nameof(options));
        }

        return options;
    }

    /// <summary>A declared <c>x-amz-trailer</c> we cannot verify is refused here rather than waved through at
    /// the end of the body: an unknown algorithm must never look like a checksum that passed.</summary>
    private static IS3ChecksumHasher? CreateChecksumHasher(AwsChunkedOptions options)
    {
        if (options.TrailerHeaderName is null)
        {
            return null;
        }

        return S3Checksums.CreateHasher(options.TrailerHeaderName)
            ?? throw new S3ProtocolException(
                "InvalidRequest",
                $"The trailer '{options.TrailerHeaderName}' names an unsupported checksum algorithm.");
    }

    private async ValueTask BeginChunkAsync(CancellationToken ct)
    {
        var header = await ReadLineAsync(ct).ConfigureAwait(false);
        var (size, signature) = ParseChunkHeader(header);

        if (_options.SignedChunks && signature is null)
        {
            throw Incomplete("A chunk in a signed aws-chunked body carries no chunk-signature.");
        }

        _chunkSignature = signature;

        if (size > 0)
        {
            _chunkRemaining = size;
            return;
        }

        // The zero chunk closes the body: its (empty) payload is signed too, then the trailer section runs to
        // the blank line and nothing after that belongs to us.
        VerifyChunkSignature();
        await ReadTrailersAsync(ct).ConfigureAwait(false);
        VerifyChecksumTrailer();
        VerifyDecodedLength();
        _finished = true;
    }

    private static (long Size, string? Signature) ParseChunkHeader(string header)
    {
        var semicolon = header.IndexOf(';', StringComparison.Ordinal);
        var sizeText = (semicolon < 0 ? header : header[..semicolon]).Trim();

        if (sizeText.Length is 0 or > 16 ||
            !long.TryParse(sizeText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var size) ||
            size < 0)
        {
            throw Incomplete("A chunk size line in the request body is malformed.");
        }

        string? signature = null;
        if (semicolon >= 0)
        {
            foreach (var parameter in header[(semicolon + 1)..].Split(';'))
            {
                var trimmed = parameter.Trim();
                if (trimmed.StartsWith(ChunkSignatureParameter, StringComparison.OrdinalIgnoreCase))
                {
                    signature = trimmed[ChunkSignatureParameter.Length..];
                }
            }
        }

        return (size, signature);
    }

    private void VerifyChunkSignature()
    {
        if (!_options.SignedChunks)
        {
            return;
        }

        var chunkHash = SigV4Canonical.Hex(_chunkHash!.GetHashAndReset());

        if (_chunkSignature is null)
        {
            throw Incomplete("A chunk in a signed aws-chunked body carries no chunk-signature.");
        }

        var stringToSign = string.Join(
            '\n', ChunkStringToSignPrefix, _options.Timestamp, _options.Scope, _previousSignature,
            EmptySha256, chunkHash);

        var expected = SigV4Signer.SignWithKey(_options.SigningKey!, stringToSign);
        if (!HexEquals(expected, _chunkSignature))
        {
            throw new S3ProtocolException(
                "InvalidChunkSignature",
                "The chunk signature does not match the signature we calculated.");
        }

        _previousSignature = expected;
    }

    private async ValueTask ReadTrailersAsync(CancellationToken ct)
    {
        // Without ExpectTrailer the zero chunk is followed by nothing but the terminating CRLF. Anything else
        // would be an unsigned trailer smuggled into a signed body, so refuse it rather than record it.
        if (!_options.ExpectTrailer)
        {
            var terminator = await ReadLineAsync(ct).ConfigureAwait(false);
            if (terminator.Length != 0)
            {
                throw new S3ProtocolException(
                    "InvalidRequest",
                    "The request body carries trailers that the request did not declare.");
            }

            return;
        }

        var canonical = new StringBuilder();
        string? trailerSignature = null;
        var lines = 0;

        while (true)
        {
            var line = await ReadLineAsync(ct).ConfigureAwait(false);
            if (line.Length == 0)
            {
                break;
            }

            if (++lines > MaxTrailerLines || canonical.Length + line.Length > MaxTrailerBytes)
            {
                throw new S3ProtocolException(
                    "InvalidRequest",
                    $"The request body carries more than {MaxTrailerLines} trailer lines or more than " +
                    $"{MaxTrailerBytes} bytes of them.");
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            if (colon <= 0)
            {
                throw Incomplete("A trailer line in the request body is malformed.");
            }

            var name = line[..colon].Trim().ToLowerInvariant();
            var value = line[(colon + 1)..].Trim();

            if (string.Equals(name, TrailerSignatureName, StringComparison.Ordinal))
            {
                trailerSignature = value;
                continue;
            }

            _trailers[name] = value;
            canonical.Append(name).Append(':').Append(value).Append('\n');
        }

        if (!_options.SignedChunks)
        {
            return;
        }

        if (trailerSignature is null)
        {
            throw Incomplete("A signed aws-chunked body with trailers carries no x-amz-trailer-signature.");
        }

        var stringToSign = string.Join(
            '\n', TrailerStringToSignPrefix, _options.Timestamp, _options.Scope, _previousSignature,
            SigV4Canonical.Sha256Hex(Encoding.UTF8.GetBytes(canonical.ToString())));

        if (!HexEquals(SigV4Signer.SignWithKey(_options.SigningKey!, stringToSign), trailerSignature))
        {
            throw new S3ProtocolException(
                "InvalidChunkSignature",
                "The trailer signature does not match the signature we calculated.");
        }
    }

    private void VerifyChecksumTrailer()
    {
        if (_checksum is null)
        {
            return;
        }

        var name = _options.TrailerHeaderName!.ToLowerInvariant();
        if (!_trailers.TryGetValue(name, out var declared))
        {
            throw Incomplete($"The request declared the trailer '{name}' but the body did not send it.");
        }

        if (!string.Equals(declared, _checksum.ToBase64(), StringComparison.Ordinal))
        {
            throw new S3ProtocolException(
                "BadDigest",
                "The checksum you sent did not match what we received.");
        }
    }

    private void VerifyDecodedLength()
    {
        if (_options.DecodedContentLength >= 0 && _decoded != _options.DecodedContentLength)
        {
            throw Incomplete(
                "You did not send the number of bytes specified by the x-amz-decoded-content-length header.");
        }
    }

    /// <summary>Reads one CRLF-terminated line, a byte at a time so nothing past it is consumed.</summary>
    private async ValueTask<string> ReadLineAsync(CancellationToken ct)
    {
        var length = 0;
        var sawCarriageReturn = false;

        while (true)
        {
            var read = await _inner.ReadAsync(_scratch.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw Incomplete("The request body ended in the middle of a chunk header.");
            }

            var value = _scratch[0];

            if (sawCarriageReturn)
            {
                if (value != (byte)'\n')
                {
                    throw Incomplete("A chunk header in the request body is malformed.");
                }

                return Encoding.ASCII.GetString(_lineBuffer, 0, length);
            }

            if (value == (byte)'\r')
            {
                sawCarriageReturn = true;
                continue;
            }

            if (length == MaxLineLength)
            {
                throw Incomplete("A chunk header in the request body is too long.");
            }

            _lineBuffer[length++] = value;
        }
    }

    private async ValueTask ExpectCrlfAsync(CancellationToken ct)
    {
        var filled = 0;
        while (filled < 2)
        {
            var read = await _inner.ReadAsync(_scratch.AsMemory(filled, 2 - filled), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw Incomplete("The request body ended in the middle of a chunk.");
            }

            filled += read;
        }

        if (_scratch[0] != (byte)'\r' || _scratch[1] != (byte)'\n')
        {
            throw Incomplete("A chunk in the request body is not terminated by CRLF.");
        }
    }

    private static bool HexEquals(string expected, string provided) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected),
            Encoding.ASCII.GetBytes(provided.ToLowerInvariant()));

    private static S3ProtocolException Incomplete(string message) => new("IncompleteBody", message);
}

using System.Globalization;
using System.Text;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3;

/// <summary>Hand-built <c>aws-chunked</c> uploads (DS §9.3) — the one shape the AWS SDK will not produce on
/// demand, because it refuses to send a chunk whose signature it knows is wrong. The framing is
/// <c>&lt;hex-size&gt;;chunk-signature=&lt;64 hex&gt;\r\n&lt;bytes&gt;\r\n</c>, a zero chunk, then a blank
/// line; <see cref="Tampered"/> signs each chunk correctly and then flips one byte of the last one, which is
/// exactly what a corrupted (or forged) upload looks like from the server's side.</summary>
public static class S3ChunkedRequest
{
    private const string Region = "us-east-1";
    private const string Service = "s3";
    private const int ChunkSize = 8192;

    /// <summary>A well-formed signed-chunk <c>PutObject</c>, and the bytes it should store — the control for
    /// <see cref="Tampered"/>, so a 403 there cannot be mistaken for a mistake in this builder.</summary>
    public static (HttpRequestMessage Request, byte[] Body) Valid(
        PspsFactory factory,
        string target,
        string accessKeyId,
        string secret)
    {
        var request = Build(factory, target, accessKeyId, secret, tamper: false);
        return (request, [.. Pattern(ChunkSize, 1), .. Pattern(ChunkSize, 2)]);
    }

    /// <summary>A signed-chunk <c>PutObject</c> whose second chunk does not hash to what its signature says.
    /// The request itself verifies; the failure can only surface once the body is being read.</summary>
    public static HttpRequestMessage Tampered(
        PspsFactory factory,
        string target,
        string accessKeyId,
        string secret) =>
        Build(factory, target, accessKeyId, secret, tamper: true);

    private static HttpRequestMessage Build(
        PspsFactory factory,
        string target,
        string accessKeyId,
        string secret,
        bool tamper)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(target);

        var host = new Uri(factory.BaseAddress).Authority;
        var timestamp = DateTimeOffset.UtcNow;
        var amzDate = timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var credential = new SigV4Credential(accessKeyId, amzDate[..8], Region, Service);
        var scope = SigV4Signer.Scope(credential);
        var signingKey = SigV4Canonical.SigningKey(secret, amzDate[..8], Region, Service);

        var first = Pattern(ChunkSize, 1);
        var second = Pattern(ChunkSize, 2);
        var decodedLength = first.Length + second.Length;

        var canonicalHeaders =
            "content-encoding:aws-chunked\n" +
            $"host:{host}\n" +
            $"x-amz-content-sha256:{SigV4Parser.StreamingSignedPayload}\n" +
            $"x-amz-date:{amzDate}\n" +
            $"x-amz-decoded-content-length:{decodedLength.ToString(CultureInfo.InvariantCulture)}\n";
        const string signedHeaders = "content-encoding;host;x-amz-content-sha256;x-amz-date;x-amz-decoded-content-length";

        var canonicalRequest = SigV4Signer.CanonicalRequest(
            "PUT", target, "", canonicalHeaders, signedHeaders, SigV4Parser.StreamingSignedPayload);
        var seed = SigV4Signer.Sign(
            secret, credential, SigV4Signer.StringToSign(amzDate, scope, canonicalRequest));

        var body = Encode(signingKey, scope, amzDate, seed, first, second, tamper);

        var request = new HttpRequestMessage(HttpMethod.Put, target)
        {
            Content = new ByteArrayContent(body),
        };

        request.Headers.TryAddWithoutValidation("x-amz-date", amzDate);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", SigV4Parser.StreamingSignedPayload);
        request.Headers.TryAddWithoutValidation(
            "x-amz-decoded-content-length", decodedLength.ToString(CultureInfo.InvariantCulture));
        request.Content.Headers.TryAddWithoutValidation("content-encoding", "aws-chunked");
        request.Headers.TryAddWithoutValidation(
            "Authorization",
            $"{SigV4Signer.Algorithm} Credential={accessKeyId}/{scope}, " +
            $"SignedHeaders={signedHeaders}, Signature={seed}");

        return request;
    }

    /// <summary>Writes both chunks and the terminator, signing each over its REAL bytes, then corrupts the
    /// second chunk's payload after the fact.</summary>
    private static byte[] Encode(
        byte[] signingKey,
        string scope,
        string timestamp,
        string seed,
        byte[] first,
        byte[] second,
        bool tamper)
    {
        var output = new MemoryStream();
        var previous = seed;

        previous = WriteChunk(output, signingKey, scope, timestamp, previous, first, tamper: false);
        previous = WriteChunk(output, signingKey, scope, timestamp, previous, second, tamper);
        WriteChunk(output, signingKey, scope, timestamp, previous, [], tamper: false);
        Write(output, "\r\n");

        return output.ToArray();
    }

    private static string WriteChunk(
        Stream output,
        byte[] signingKey,
        string scope,
        string timestamp,
        string previous,
        byte[] data,
        bool tamper)
    {
        var stringToSign = string.Join(
            '\n',
            "AWS4-HMAC-SHA256-PAYLOAD",
            timestamp,
            scope,
            previous,
            SigV4Canonical.Sha256Hex(ReadOnlySpan<byte>.Empty),
            SigV4Canonical.Sha256Hex(data));
        var signature = SigV4Signer.SignWithKey(signingKey, stringToSign);

        Write(output, data.Length.ToString("x", CultureInfo.InvariantCulture) + ";chunk-signature=" + signature + "\r\n");

        if (data.Length > 0)
        {
            var payload = (byte[])data.Clone();
            if (tamper)
            {
                payload[^1] ^= 0xFF;
            }

            output.Write(payload);
            Write(output, "\r\n");
        }

        return signature;
    }

    private static void Write(Stream output, string text) => output.Write(Encoding.ASCII.GetBytes(text));

    private static byte[] Pattern(int length, byte seed)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)((i + seed) % 251);
        }

        return bytes;
    }
}

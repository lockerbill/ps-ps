using System.Globalization;
using Psps.Core.Domain;
using Psps.Core.Services;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Api.S3;

/// <summary>The bridge between SigV4 verification (DS §9.3) and the router: it turns a
/// <see cref="SigV4Result"/> into either the S3 error the client should see or the
/// <see cref="S3Principal"/> that signed, and it opens the request body — decoding <c>aws-chunked</c>
/// framing when the payload hash says the body is streamed.</summary>
public sealed class S3Auth(S3CredentialService credentials)
{
    /// <summary>Bytes a decoded body will yield and the stream to read them from.</summary>
    public sealed record S3Body(Stream Stream, long? Length);

    /// <summary>The S3 answer for a verification failure, or null when the request verified. S3 answers 403
    /// for every one of these, including the anonymous case: a caller who cannot prove who they are gets the
    /// same answer as one who is not allowed in.</summary>
    public static S3Exception? Failure(SigV4Result result, string resource)
    {
        ArgumentNullException.ThrowIfNull(result);

        if (result.Failure == SigV4Failure.None)
        {
            return null;
        }

        var message = result.Message ?? "Access denied.";

        return result.Failure switch
        {
            SigV4Failure.InvalidAccessKeyId => new S3Exception(403, "InvalidAccessKeyId", message, resource),
            SigV4Failure.SignatureDoesNotMatch => new S3Exception(
                403, "SignatureDoesNotMatch", message, resource, SignatureDetail(result)),
            SigV4Failure.RequestTimeTooSkewed => new S3Exception(403, "RequestTimeTooSkewed", message, resource),
            SigV4Failure.InvalidService => new S3Exception(403, "SignatureDoesNotMatch", message, resource),
            SigV4Failure.UnsupportedAlgorithm => new S3Exception(400, "InvalidRequest", message, resource),
            SigV4Failure.MalformedAuth => new S3Exception(400, "AuthorizationHeaderMalformed", message, resource),

            // MissingAuth (nobody signed at all) and ExpiredPresign both read as AccessDenied, which is what
            // S3 answers for an anonymous request against a private bucket and for a stale presigned URL.
            _ => new S3Exception(403, "AccessDenied", message, resource),
        };
    }

    /// <summary>The debugging elements S3 puts in a <c>SignatureDoesNotMatch</c> body, and only those: the
    /// access key id, what we signed and what the client sent. The secret is not part of any of them.</summary>
    private static Dictionary<string, string> SignatureDetail(SigV4Result result)
    {
        var detail = new Dictionary<string, string>(StringComparer.Ordinal);

        if (result.Parsed is { } parsed)
        {
            detail["AWSAccessKeyId"] = parsed.Credential.AccessKeyId;
            detail["SignatureProvided"] = parsed.Signature;
        }

        if (result.StringToSign is { } stringToSign)
        {
            detail["StringToSign"] = stringToSign;
            detail["StringToSignBytes"] = S3ErrorWriter.HexBytes(stringToSign);
        }

        if (result.CanonicalRequest is { } canonicalRequest)
        {
            detail["CanonicalRequest"] = canonicalRequest;
        }

        return detail;
    }

    /// <summary>True when the scope that signed is enough for an operation needing
    /// <paramref name="required"/> (admin ⊇ rw ⊇ ro, DS §9.2).</summary>
    public static bool Allows(S3Principal principal, ApiScope required)
    {
        ArgumentNullException.ThrowIfNull(principal);
        return principal.Scope >= required;
    }

    /// <summary>The body to hand the handler. A plain payload is <c>Request.Body</c> with its
    /// <c>Content-Length</c>; an <c>aws-chunked</c> one is wrapped in an
    /// <see cref="AwsChunkedDecoderStream"/> that strips the framing, verifies each chunk signature (or the
    /// checksum trailer) as the bytes go past, and yields exactly
    /// <c>x-amz-decoded-content-length</c> bytes.</summary>
    public async Task<S3Body> OpenBodyAsync(HttpContext http, SigV4Parsed parsed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(parsed);

        var request = http.Request;
        var signedChunks = parsed.PayloadHash is SigV4Parser.StreamingSignedPayload
            or SigV4Parser.StreamingSignedPayloadTrailer;
        var expectTrailer = parsed.PayloadHash is SigV4Parser.StreamingSignedPayloadTrailer
            or SigV4Parser.StreamingUnsignedPayloadTrailer;

        if (!signedChunks && !expectTrailer)
        {
            return new S3Body(request.Body, request.ContentLength);
        }

        var decodedLength = DecodedContentLength(request);

        byte[]? signingKey = null;
        if (signedChunks)
        {
            // The chunk chain is signed with the same key as the request itself, which means the secret —
            // which SigV4Result deliberately does not carry, so that a verified result can be passed around
            // without a secret in it. One extra lookup on the streaming-upload path buys that.
            var found = await credentials.LookupAsync(parsed.Credential.AccessKeyId, ct).ConfigureAwait(false)
                ?? throw new S3Exception(
                    403, "InvalidAccessKeyId", "The AWS access key id you provided does not exist in our records.");

            signingKey = SigV4Canonical.SigningKey(
                found.Secret, parsed.Credential.Date, parsed.Credential.Region, parsed.Credential.Service);
        }

        // The trailer name is only meaningful when the payload marker actually promises a trailer section;
        // passing one otherwise would have the decoder look for something the client never sends.
        var trailerName = expectTrailer ? request.Headers["x-amz-trailer"].ToString() : null;

        var options = new AwsChunkedOptions(
            SignedChunks: signedChunks,
            ExpectTrailer: expectTrailer,
            SigningKey: signingKey,
            Scope: SigV4Signer.Scope(parsed.Credential),
            Timestamp: parsed.Timestamp.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture),
            SeedSignature: parsed.Signature,
            TrailerHeaderName: string.IsNullOrWhiteSpace(trailerName) ? null : trailerName,
            DecodedContentLength: decodedLength);

        return new S3Body(new AwsChunkedDecoderStream(request.Body, options), decodedLength);
    }

    /// <summary>A chunked body's real length. It is not optional: without it there is no way to tell a body
    /// that ended early from one that ended, and no way to reserve space for the upload.</summary>
    private static long DecodedContentLength(HttpRequest request)
    {
        var header = request.Headers["x-amz-decoded-content-length"].ToString();
        if (!long.TryParse(header, NumberStyles.None, CultureInfo.InvariantCulture, out var length))
        {
            throw new S3Exception(
                411,
                "MissingContentLength",
                "You must provide the x-amz-decoded-content-length HTTP header with a streaming payload.");
        }

        return length;
    }
}

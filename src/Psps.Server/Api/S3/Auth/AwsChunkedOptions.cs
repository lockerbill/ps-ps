namespace Psps.Server.Api.S3.Auth;

/// <summary>How to decode one aws-chunked request body (DS §9.3). The values come from the verified SigV4
/// result and the request headers: <see cref="SignedChunks"/> from
/// <c>STREAMING-AWS4-HMAC-SHA256-PAYLOAD[-TRAILER]</c>, <see cref="ExpectTrailer"/> from the <c>-TRAILER</c>
/// variants, <see cref="TrailerHeaderName"/> from <c>x-amz-trailer</c> and
/// <see cref="DecodedContentLength"/> from <c>x-amz-decoded-content-length</c>.</summary>
/// <param name="SignedChunks">Each chunk carries a <c>chunk-signature</c> that must verify.</param>
/// <param name="ExpectTrailer">Trailer lines follow the zero chunk.</param>
/// <param name="SigningKey">The SigV4 signing key for the request's scope; required when signing chunks.</param>
/// <param name="Scope">Credential scope, <c>yyyyMMdd/region/s3/aws4_request</c>.</param>
/// <param name="Timestamp">The request timestamp, <c>yyyyMMddTHHmmssZ</c>.</param>
/// <param name="SeedSignature">The signature of the request itself, which seeds the chunk chain.</param>
/// <param name="TrailerHeaderName">The checksum trailer to verify, e.g. <c>x-amz-checksum-crc32</c>.</param>
/// <param name="DecodedContentLength">Expected number of decoded bytes; negative means "do not check".</param>
public sealed record AwsChunkedOptions(
    bool SignedChunks,
    bool ExpectTrailer,
    byte[]? SigningKey,
    string? Scope,
    string? Timestamp,
    string? SeedSignature,
    string? TrailerHeaderName,
    long DecodedContentLength);

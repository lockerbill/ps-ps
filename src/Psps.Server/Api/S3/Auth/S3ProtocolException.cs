namespace Psps.Server.Api.S3.Auth;

/// <summary>A request body that does not obey the S3 wire protocol: bad aws-chunked framing, a chunk
/// signature that does not verify, or a checksum trailer that does not match. <see cref="Code"/> is the S3
/// error code family the router maps to an HTTP status and an XML error body (FS §15).</summary>
public sealed class S3ProtocolException(string code, string message) : Exception(message)
{
    /// <summary>One of <c>IncompleteBody</c>, <c>InvalidChunkSignature</c>, <c>BadDigest</c>,
    /// <c>XAmzContentSHA256Mismatch</c>.</summary>
    public string Code { get; } = code;
}

using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Server.Api.S3;

/// <summary>Everything a handler needs about one verified S3 request. Built by <see cref="S3Router"/> after
/// the signature has verified and the scope has been checked, so a handler never authenticates or authorises
/// anything itself.</summary>
public sealed class S3Context
{
    public required HttpContext Http { get; init; }

    /// <summary>Who signed the request; already known to hold the scope the operation needs.</summary>
    public required S3Principal Principal { get; init; }

    /// <summary>The bucket, or null for a request to <c>/</c> (only <c>ListBuckets</c>).</summary>
    public required string? Bucket { get; init; }

    /// <summary>The key below the bucket, without a leading slash; the empty string for a bucket
    /// operation.</summary>
    public required string Key { get; init; }

    public required string RequestId { get; init; }

    /// <summary>The request body, already decoded when the payload was <c>aws-chunked</c> — read it, never
    /// <c>Http.Request.Body</c>, or an upload will be written with its chunk framing still in it.</summary>
    public required Stream Body { get; init; }

    /// <summary>Bytes the body will yield: <c>x-amz-decoded-content-length</c> for a chunked payload,
    /// <c>Content-Length</c> otherwise, null when neither was sent.</summary>
    public required long? BodyLength { get; init; }

    public HttpRequest Request => Http.Request;

    public HttpResponse Response => Http.Response;

    public CancellationToken Ct => Http.RequestAborted;

    /// <summary><c>/bucket/key</c> — the <c>&lt;Resource&gt;</c> of any error raised while handling this
    /// request.</summary>
    public string Resource => Bucket is null ? "/" : Key.Length == 0 ? $"/{Bucket}" : $"/{Bucket}/{Key}";

    /// <summary>The bucket as a virtual path, or the S3 error for a name the path rules refuse. Never null
    /// for an operation the router only dispatches with a bucket present.</summary>
    public VirtualPath BucketPath()
    {
        if (Bucket is null)
        {
            throw new S3Exception(400, "InvalidBucketName", "The specified bucket is not valid.", Resource);
        }

        return VirtualPath.Parse("/" + Bucket);
    }
}

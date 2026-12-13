namespace Psps.Server.Api.S3;

/// <summary>A protocol-level failure on the S3 surface, already expressed in S3's own vocabulary: an HTTP
/// status and one of the standard error <see cref="Code"/>s (FS §14.3). Handlers throw this directly when
/// they know the S3 answer; everything else reaches <see cref="S3ErrorMapper"/>, which turns a Core or
/// adapter exception into one of these.</summary>
/// <param name="status">HTTP status to answer with.</param>
/// <param name="code">The S3 error code, e.g. <c>NoSuchBucket</c>.</param>
/// <param name="message">The <c>&lt;Message&gt;</c> element; must never carry a secret or a provider path.</param>
/// <param name="resource">The <c>&lt;Resource&gt;</c> element, normally <c>/bucket/key</c>.</param>
/// <param name="extra">Extra elements appended inside <c>&lt;Error&gt;</c> in insertion order — how a
/// <c>SignatureDoesNotMatch</c> carries the canonical request and string to sign.</param>
public sealed class S3Exception(
    int status,
    string code,
    string message,
    string? resource = null,
    IReadOnlyDictionary<string, string>? extra = null)
    : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public string? Resource { get; } = resource;

    public IReadOnlyDictionary<string, string>? Extra { get; } = extra;

    /// <summary>The same error against a different resource. The router fills the resource in centrally, so
    /// a handler can throw without repeating the path it was already given.</summary>
    public S3Exception WithResource(string? resource) =>
        Resource is not null || resource is null ? this : new S3Exception(Status, Code, Message, resource, Extra);
}

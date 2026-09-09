namespace Psps.Server.Api.S3;

/// <summary>What a read of a subresource psps does not implement is answered with: either an error
/// (<see cref="ErrorCode"/> set) or a canned document rooted at <see cref="Root"/> holding
/// <see cref="Elements"/>.</summary>
/// <param name="Status">HTTP status of the answer.</param>
/// <param name="ErrorCode">The S3 error code, or null when the answer is a document rather than an error.</param>
/// <param name="Message">The error message; ignored when <paramref name="ErrorCode"/> is null.</param>
/// <param name="Root">The root element of the canned document; ignored when this is an error.</param>
/// <param name="Elements">Child elements of the canned document, in order.</param>
public sealed record S3SubresourceAnswer(
    int Status,
    string? ErrorCode,
    string? Message,
    string? Root,
    IReadOnlyList<KeyValuePair<string, string>> Elements);

/// <summary>The query keys that name an operation of their own — <c>?acl</c>, <c>?lifecycle</c>,
/// <c>?somethingNobodyHasHeardOf</c> — as against the ones that are merely parameters of the operation the
/// method already names (<c>?prefix=</c>, <c>?uploadId=</c>, a presigned URL's <c>X-Amz-*</c>).
///
/// <para>The distinction has to be made by an allow-list rather than by a list of subresources, because the
/// dangerous case is the one nobody thought of: an unrecognised <c>?policy</c>-shaped key that falls through
/// to the plain method would make <c>GET /photos?policy</c> <em>list the bucket</em>, and the client would
/// read a listing as a policy document. Anything not on the list below is therefore a subresource, and a
/// subresource psps has no answer for is <c>NotImplemented</c> (FS §14.2).</para></summary>
public static class S3Subresource
{
    /// <summary>Query keys that are parameters, not operations. Matched case-insensitively so a client that
    /// spells the presigning parameters <c>x-amz-date</c> is not told the whole request is unimplemented.</summary>
    private static readonly HashSet<string> Parameters = new(StringComparer.OrdinalIgnoreCase)
    {
        // Operations the router resolves by name.
        "acl", "tagging", "versioning", "location", "delete", "uploads", "uploadId",

        // Listing (v1, v2 and multipart) and part addressing.
        "list-type", "prefix", "delimiter", "marker", "max-keys", "encoding-type",
        "continuation-token", "start-after", "fetch-owner",
        "key-marker", "upload-id-marker", "max-uploads", "max-parts", "part-number-marker", "partNumber",

        // GetObject: the response-header overrides, and the version that is always the only one there is.
        "versionId",
        "response-content-type", "response-content-language", "response-expires",
        "response-cache-control", "response-content-disposition", "response-content-encoding",

        // SigV4 in the query string (a presigned URL), and the operation tag some SDKs append to defeat
        // caching. Neither says anything about which operation this is.
        "X-Amz-Algorithm", "X-Amz-Credential", "X-Amz-Date", "X-Amz-Expires", "X-Amz-SignedHeaders",
        "X-Amz-Signature", "X-Amz-Security-Token", "X-Amz-Content-Sha256", "x-id",
    };

    /// <summary>The subresources psps answers with something other than <c>NotImplemented</c>: the
    /// "never configured" 404s that <c>aws s3 ls</c> and Cyberduck probe for and treat as normal, and the
    /// empty documents S3 returns for a bucket that has none of that thing set. Answering 501 to these
    /// makes a client report the endpoint as broken, which is why they are here at all.</summary>
    private static readonly Dictionary<string, S3SubresourceAnswer> Answers = new(StringComparer.Ordinal)
    {
        ["encryption"] = NotConfigured(
            "ServerSideEncryptionConfigurationNotFoundError",
            "The server side encryption configuration was not found."),
        ["website"] = NotConfigured(
            "NoSuchWebsiteConfiguration", "The specified bucket does not have a website configuration."),
        ["publicAccessBlock"] = NotConfigured(
            "NoSuchPublicAccessBlockConfiguration", "The public access block configuration was not found."),
        ["ownershipControls"] = NotConfigured(
            "OwnershipControlsNotFoundError", "The bucket ownership controls were not found."),

        // There is one account and nobody is billed for a request, so the payer is always the owner.
        ["requestPayment"] = Canned(
            "RequestPaymentConfiguration", new KeyValuePair<string, string>("Payer", "BucketOwner")),
        ["logging"] = Canned("BucketLoggingStatus"),
        ["notification"] = Canned("NotificationConfiguration"),
    };

    /// <summary>The subresource this request names, or null when every query key is a parameter of the
    /// operation the method already names.</summary>
    public static string? Find(IQueryCollection query)
    {
        ArgumentNullException.ThrowIfNull(query);

        foreach (var (key, _) in query)
        {
            if (!Parameters.Contains(key))
            {
                return key;
            }
        }

        return null;
    }

    /// <summary>How a <em>read</em> of <paramref name="name"/> is answered, or null when psps has nothing
    /// to say about it and the answer is <c>NotImplemented</c>. Writes are never in here: psps cannot honour
    /// a lifecycle rule or an encryption configuration, and accepting one silently would be a lie the client
    /// has no way to detect.</summary>
    public static S3SubresourceAnswer? Read(string name) =>
        Answers.TryGetValue(name, out var answer) ? answer : null;

    private static S3SubresourceAnswer NotConfigured(string code, string message) =>
        new(404, code, message, null, []);

    private static S3SubresourceAnswer Canned(string root, params KeyValuePair<string, string>[] elements) =>
        new(200, null, null, root, elements);
}

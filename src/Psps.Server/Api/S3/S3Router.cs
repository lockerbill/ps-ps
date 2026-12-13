using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Server.Api.S3.Auth;
using Psps.Server.Api.S3.Handlers;
using Psps.Server.Metrics;
using Serilog;

namespace Psps.Server.Api.S3;

/// <summary>Every S3 operation psps answers, named as the AWS API names them (FS §14.2). The router
/// resolves one of these from the method plus the query keys before it does anything else, because the name
/// is what decides the scope the caller needs and what the logs are keyed by.</summary>
public enum S3Operation
{
    ListBuckets,
    CreateBucket,
    DeleteBucket,
    HeadBucket,
    GetBucketLocation,
    GetBucketVersioning,
    PutBucketVersioning,
    GetBucketAcl,
    PutBucketAcl,
    GetBucketTagging,
    PutBucketTagging,
    DeleteBucketTagging,
    ListObjects,
    ListObjectsV2,
    ListMultipartUploads,
    DeleteObjects,
    GetObject,
    HeadObject,
    PutObject,

    /// <summary>A <c>PUT</c> that carries <c>x-amz-copy-source</c>: same method and route as
    /// <see cref="PutObject"/>, but it never reads a body.</summary>
    CopyObject,
    DeleteObject,
    GetObjectAcl,
    PutObjectAcl,
    GetObjectTagging,
    PutObjectTagging,
    DeleteObjectTagging,
    CreateMultipartUpload,
    UploadPart,

    /// <summary>A <c>?partNumber</c> <c>PUT</c> carrying <c>x-amz-copy-source</c>: same request line as
    /// <see cref="UploadPart"/>, but the part's bytes are a range of an existing object and no body is
    /// read (FS §14.2). Needs <c>rw</c>, like every write.</summary>
    UploadPartCopy,
    ListParts,
    CompleteMultipartUpload,
    AbortMultipartUpload,

    /// <summary>Reading a subresource psps does not implement — lifecycle, CORS, policy, encryption, or one
    /// nobody has heard of. Recognised so it answers the canned document, the "never configured" 404 or
    /// <c>NotImplemented</c> in S3 XML, rather than falling into the plain method's branch and being served
    /// a bucket listing (FS §14.2).</summary>
    GetSubresource,

    /// <summary>Writing one. Split from <see cref="GetSubresource"/> only for the scope: reading what the
    /// server cannot do needs no more than <c>ro</c>, so a read-only credential is told <c>NotImplemented</c>
    /// rather than <c>AccessDenied</c> for a scope the request never needed (DS §9.2).</summary>
    PutSubresource,
}

/// <summary>The single endpoint behind the whole S3 surface (DS §10.2). One request goes: response headers
/// → bucket/key resolution → SigV4 verification → scope check → dispatch → handler, wrapped in one
/// try/catch that turns anything at all into an S3 XML error body. Nothing on this path may reach
/// <c>PspsExceptionHandler</c>, whose JSON envelope no S3 client can read.</summary>
public sealed class S3Router(
    SigV4Verifier verifier,
    BucketHandlers buckets,
    ListHandlers lists,
    ObjectHandlers objects,
    MultipartHandlers multipart,
    MiscHandlers misc,
    IPspsSettings settings,
    IDiagnosticContext diagnostics,
    ILogger<S3Router> log)
{
    public async Task HandleAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);

        var requestId = http.TraceIdentifier;

        // Declared out here so the catch-all below can still name the request when the failure happened
        // before the path was resolved or the operation was known.
        string? bucket = null;
        var resource = http.Request.Path.Value ?? "/";
        S3Operation? operation = null;

        try
        {
            // Inside the try, all of it: anything escaping this method would land in PspsExceptionHandler
            // and answer an S3 client with the FS §15 JSON envelope, which no S3 client can read.
            S3Headers.Apply(http.Response, requestId);

            string key;
            (bucket, key) = S3RequestParser.ResolveBucketAndKey(
                http.Request, settings.Current.S3.VirtualHostBase);
            resource = bucket is null ? "/" : key.Length == 0 ? $"/{bucket}" : $"/{bucket}/{key}";

            // Bucket, but never the key: FS §14 keys are user data and DS §13 keeps them out of the log.
            diagnostics.Set("S3Bucket", bucket);

            // Resolved before the signature is checked, but only so the request is COUNTED under its
            // operation name (psps_requests_total's route label, DS §13) — an unsigned GetObject is still a
            // GetObject. A method S3 has no operation for is not refused until after verification, below, so
            // the order in which errors are reported is unchanged.
            var resolved = TryResolve(http.Request, bucket, key);
            if (resolved is { } name && http.Features.Get<RequestMetricsFeature>() is { } metricsLabel)
            {
                metricsLabel.Route = name.ToString();
            }

            var verified = await verifier
                .VerifyAsync(S3RequestParser.CreateView(http.Request), http.RequestAborted)
                .ConfigureAwait(false);

            if (S3Auth.Failure(verified, resource) is { } failure)
            {
                await FailAsync(http, failure, null, bucket, requestId, exception: null).ConfigureAwait(false);
                return;
            }

            operation = resolved ?? Resolve(http.Request, bucket, key);
            diagnostics.Set("S3Op", operation.ToString());

            var principal = verified.Principal!;
            if (!S3Auth.Allows(principal, RequiredScope(operation.Value)))
            {
                throw new S3Exception(403, "AccessDenied", "Access Denied", resource);
            }

            RejectUnaddressableBucket(operation.Value, bucket, resource);

            var body = S3Auth.OpenBody(http, verified);

            var context = new S3Context
            {
                Http = http,
                Principal = principal,
                Bucket = bucket,
                Key = key,
                RequestId = requestId,
                Body = body.Stream,
                BodyLength = body.Length,
            };

            await DispatchAsync(operation.Value, context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // The client is gone; there is nobody left to answer.
        }
        catch (Exception ex)
        {
            await FailAsync(http, S3ErrorMapper.Map(ex, resource), operation, bucket, requestId, ex)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Logs one refused request, then writes its XML body. <em>Every</em> mapped error is logged —
    /// at Error with the exception when the status is 5xx (a bug or a provider failure), at Warning
    /// otherwise — because the client's copy of the answer can be lost: a failure raised once the response
    /// has started (a chunk signature that does not verify partway through an upload, say) can only be
    /// reported by resetting the connection, and then this log line is the sole record that it happened.
    /// The operation and the bucket are named; the key never is, because it is user data (DS §13).</summary>
    private async Task FailAsync(
        HttpContext http,
        S3Exception error,
        S3Operation? operation,
        string? bucket,
        string requestId,
        Exception? exception)
    {
        var operationName = operation?.ToString();

        if (error.Status >= StatusCodes.Status500InternalServerError)
        {
            // The client is told only the code; the detail — a provider path, a stack — stays in the log
            // under the request id it was given, exactly as PspsExceptionHandler does for REST.
            log.LogError(
                exception,
                "S3 {S3Op} on {S3Bucket} failed for request {RequestId}: {Status} {Code}",
                operationName,
                bucket,
                requestId,
                error.Status,
                error.Code);
        }
        else
        {
            log.LogWarning(
                exception,
                "S3 {S3Op} on {S3Bucket} refused for request {RequestId}: {Status} {Code}",
                operationName,
                bucket,
                requestId,
                error.Status,
                error.Code);
        }

        if (http.RequestAborted.IsCancellationRequested)
        {
            // The client is gone (the mapping table's "aborted request writes nothing" row). The log line
            // above is the whole record; attempting the write would only throw on the cancelled token.
            return;
        }

        if (http.Response.HasStarted)
        {
            log.LogWarning(
                "S3 {S3Op} on {S3Bucket} for request {RequestId}: response already started; connection aborted",
                operationName,
                bucket,
                requestId);
        }

        await S3ErrorWriter.WriteAsync(http, error, http.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>Ruling: a bucket name the path rules can never hold does not <em>exist</em>, so every
    /// operation but <c>CreateBucket</c> answers <c>NoSuchBucket</c> for it rather than
    /// <c>InvalidBucketName</c>. Creating is the one request that asks for a name, so there a bad name is an
    /// argument error and <c>VirtualPath.Parse</c>'s <c>InvalidPathException</c> is left to reach the mapper.
    ///
    /// <para>This is what makes a <c>/v1/…</c> path with no REST route behind it come out as an S3
    /// <c>NoSuchBucket</c>: <c>v1</c> is a reserved volume name (ADR-0010), so no bucket can be called that.
    /// It also means Tasks 5–8 can call <see cref="S3Context.BucketPath"/> without guarding it.</para></summary>
    private static void RejectUnaddressableBucket(S3Operation operation, string? bucket, string resource)
    {
        if (bucket is null || operation == S3Operation.CreateBucket)
        {
            return;
        }

        if (!VirtualPath.TryParse("/" + bucket, out _, out _))
        {
            throw new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", resource);
        }
    }

    /// <summary><see cref="Resolve"/>, or null where it would refuse the method.</summary>
    private static S3Operation? TryResolve(HttpRequest request, string? bucket, string key)
    {
        try
        {
            return Resolve(request, bucket, key);
        }
        catch (S3Exception)
        {
            return null;
        }
    }

    /// <summary>Method plus query keys to an operation (DS §10.2). Every query-key operation S3 defines is
    /// recognised here, including the ones psps does not implement, so an unimplemented one answers
    /// <c>NotImplemented</c> with an S3 body instead of being mistaken for a plain object operation — a
    /// <c>GET /bucket?acl</c> must not list the bucket.</summary>
    public static S3Operation Resolve(HttpRequest request, string? bucket, string key)
    {
        ArgumentNullException.ThrowIfNull(request);

        var query = request.Query;
        var method = request.Method;

        if (bucket is null)
        {
            return HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
                ? S3Operation.ListBuckets
                : throw new S3Exception(405, "MethodNotAllowed", "The specified method is not allowed against this resource.", "/");
        }

        var isObject = key.Length > 0;

        // First, because this is the arm that decides whether a query key names an operation at all. A key
        // nobody recognised must never be quietly dropped and the request read as the plain method: that is
        // what would make GET /photos?policy answer with a bucket listing (S3Subresource explains the
        // allow-list this is built on).
        if (S3Subresource.Find(query) is not null)
        {
            return HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
                ? S3Operation.GetSubresource
                : S3Operation.PutSubresource;
        }

        if (query.ContainsKey("uploads"))
        {
            return isObject && HttpMethods.IsPost(method)
                ? S3Operation.CreateMultipartUpload
                : S3Operation.ListMultipartUploads;
        }

        if (query.ContainsKey("uploadId"))
        {
            if (HttpMethods.IsPut(method))
            {
                // Same request line as an UploadPart; only the header tells them apart, exactly as it tells
                // a CopyObject from a PutObject.
                return request.Headers.ContainsKey("x-amz-copy-source")
                    ? S3Operation.UploadPartCopy
                    : S3Operation.UploadPart;
            }

            if (HttpMethods.IsPost(method))
            {
                return S3Operation.CompleteMultipartUpload;
            }

            return HttpMethods.IsDelete(method) ? S3Operation.AbortMultipartUpload : S3Operation.ListParts;
        }

        if (query.ContainsKey("delete") && HttpMethods.IsPost(method))
        {
            return S3Operation.DeleteObjects;
        }

        if (query.ContainsKey("location"))
        {
            return S3Operation.GetBucketLocation;
        }

        if (query.ContainsKey("versioning"))
        {
            return HttpMethods.IsPut(method) ? S3Operation.PutBucketVersioning : S3Operation.GetBucketVersioning;
        }

        if (query.ContainsKey("acl"))
        {
            if (isObject)
            {
                return HttpMethods.IsPut(method) ? S3Operation.PutObjectAcl : S3Operation.GetObjectAcl;
            }

            return HttpMethods.IsPut(method) ? S3Operation.PutBucketAcl : S3Operation.GetBucketAcl;
        }

        if (query.ContainsKey("tagging"))
        {
            if (HttpMethods.IsDelete(method))
            {
                return isObject ? S3Operation.DeleteObjectTagging : S3Operation.DeleteBucketTagging;
            }

            if (HttpMethods.IsPut(method))
            {
                return isObject ? S3Operation.PutObjectTagging : S3Operation.PutBucketTagging;
            }

            return isObject ? S3Operation.GetObjectTagging : S3Operation.GetBucketTagging;
        }

        if (isObject)
        {
            if (HttpMethods.IsGet(method))
            {
                return S3Operation.GetObject;
            }

            if (HttpMethods.IsHead(method))
            {
                return S3Operation.HeadObject;
            }

            if (HttpMethods.IsPut(method))
            {
                // A copy and a put are the same request line; only the header tells them apart.
                return request.Headers.ContainsKey("x-amz-copy-source")
                    ? S3Operation.CopyObject
                    : S3Operation.PutObject;
            }

            if (HttpMethods.IsDelete(method))
            {
                return S3Operation.DeleteObject;
            }

            throw new S3Exception(
                405, "MethodNotAllowed", "The specified method is not allowed against this resource.", $"/{bucket}/{key}");
        }

        if (HttpMethods.IsGet(method))
        {
            return query.ContainsKey("list-type") ? S3Operation.ListObjectsV2 : S3Operation.ListObjects;
        }

        if (HttpMethods.IsHead(method))
        {
            return S3Operation.HeadBucket;
        }

        if (HttpMethods.IsPut(method))
        {
            return S3Operation.CreateBucket;
        }

        if (HttpMethods.IsDelete(method))
        {
            return S3Operation.DeleteBucket;
        }

        throw new S3Exception(
            405, "MethodNotAllowed", "The specified method is not allowed against this resource.", $"/{bucket}");
    }

    /// <summary>What the caller's credential must hold (DS §9.2): anything that only reads needs <c>ro</c>,
    /// everything else <c>rw</c>. The scope is checked before the operation is dispatched, so a <c>ro</c>
    /// credential attempting a write is told <c>AccessDenied</c> rather than <c>NotImplemented</c> —
    /// refusing on authorisation before revealing what the server can do is the order S3 uses too. Reading
    /// an unimplemented subresource is a read, though, and needs no more than <c>ro</c>: a monitoring tool
    /// holding a read-only key and probing <c>?lifecycle</c> is asking what the server can do, not asking to
    /// change anything.</summary>
    public static ApiScope RequiredScope(S3Operation operation) => operation switch
    {
        S3Operation.ListBuckets or
        S3Operation.HeadBucket or
        S3Operation.GetBucketLocation or
        S3Operation.GetBucketVersioning or
        S3Operation.GetBucketAcl or
        S3Operation.GetBucketTagging or
        S3Operation.ListObjects or
        S3Operation.ListObjectsV2 or
        S3Operation.ListMultipartUploads or
        S3Operation.ListParts or
        S3Operation.GetObject or
        S3Operation.HeadObject or
        S3Operation.GetObjectAcl or
        S3Operation.GetObjectTagging or
        S3Operation.GetSubresource => ApiScope.Ro,
        _ => ApiScope.Rw,
    };

    /// <summary>One arm per operation. The <c>_</c> below is unreachable today — every member of
    /// <see cref="S3Operation"/> is named — and is kept only so that adding a member is a 501 rather than a
    /// compiler error in a switch expression that would otherwise throw
    /// <see cref="System.Runtime.CompilerServices.SwitchExpressionException"/> as a 500.</summary>
    private Task DispatchAsync(S3Operation operation, S3Context ctx) => operation switch
    {
        S3Operation.ListBuckets => buckets.ListBucketsAsync(ctx),
        S3Operation.CreateBucket => buckets.CreateBucketAsync(ctx),
        S3Operation.HeadBucket => buckets.HeadBucketAsync(ctx),
        S3Operation.DeleteBucket => buckets.DeleteBucketAsync(ctx),
        S3Operation.GetBucketLocation => buckets.GetBucketLocationAsync(ctx),
        S3Operation.ListObjects => lists.ListObjectsAsync(ctx),
        S3Operation.ListObjectsV2 => lists.ListObjectsV2Async(ctx),
        S3Operation.PutObject => objects.PutObjectAsync(ctx),
        S3Operation.GetObject => objects.GetObjectAsync(ctx),
        S3Operation.HeadObject => objects.HeadObjectAsync(ctx),
        S3Operation.CopyObject => objects.CopyObjectAsync(ctx),
        S3Operation.DeleteObject => objects.DeleteObjectAsync(ctx),
        S3Operation.DeleteObjects => objects.DeleteObjectsAsync(ctx),
        S3Operation.CreateMultipartUpload => multipart.CreateMultipartUploadAsync(ctx),
        S3Operation.UploadPart => multipart.UploadPartAsync(ctx),
        S3Operation.UploadPartCopy => multipart.UploadPartCopyAsync(ctx),
        S3Operation.ListParts => multipart.ListPartsAsync(ctx),
        S3Operation.ListMultipartUploads => multipart.ListMultipartUploadsAsync(ctx),
        S3Operation.CompleteMultipartUpload => multipart.CompleteMultipartUploadAsync(ctx),
        S3Operation.AbortMultipartUpload => multipart.AbortMultipartUploadAsync(ctx),
        S3Operation.GetBucketVersioning => misc.GetBucketVersioningAsync(ctx),
        S3Operation.PutBucketVersioning => misc.PutBucketVersioningAsync(ctx),
        S3Operation.GetBucketAcl or S3Operation.GetObjectAcl => misc.GetAclAsync(ctx),
        S3Operation.PutBucketAcl or S3Operation.PutObjectAcl => misc.PutAclAsync(ctx),
        S3Operation.GetBucketTagging or S3Operation.GetObjectTagging => misc.GetTaggingAsync(ctx),
        S3Operation.PutBucketTagging or S3Operation.PutObjectTagging => misc.PutTaggingAsync(ctx),
        S3Operation.DeleteBucketTagging or S3Operation.DeleteObjectTagging => misc.DeleteTaggingAsync(ctx),
        S3Operation.GetSubresource => misc.ReadSubresourceAsync(ctx),
        S3Operation.PutSubresource => misc.WriteSubresourceAsync(ctx),
        _ => throw new S3Exception(
            501,
            "NotImplemented",
            "A header or operation you provided implies functionality that is not implemented.",
            ctx.Resource),
    };
}

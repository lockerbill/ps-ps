using Psps.Core.Domain;
using Psps.Core.Options;
using Psps.Core.Paths;
using Psps.Server.Api.S3.Auth;
using Psps.Server.Api.S3.Handlers;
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
    DeleteObject,
    GetObjectAcl,
    PutObjectAcl,
    GetObjectTagging,
    PutObjectTagging,
    DeleteObjectTagging,
    CreateMultipartUpload,
    UploadPart,
    ListParts,
    CompleteMultipartUpload,
    AbortMultipartUpload,

    /// <summary>Lifecycle, CORS and policy: recognised so they answer <c>NotImplemented</c> with an S3 XML
    /// body rather than falling into a generic branch (FS §14.2).</summary>
    BucketSubresource,
}

/// <summary>The single endpoint behind the whole S3 surface (DS §10.2). One request goes: response headers
/// → bucket/key resolution → SigV4 verification → scope check → dispatch → handler, wrapped in one
/// try/catch that turns anything at all into an S3 XML error body. Nothing on this path may reach
/// <c>PspsExceptionHandler</c>, whose JSON envelope no S3 client can read.</summary>
public sealed class S3Router(
    SigV4Verifier verifier,
    S3Auth auth,
    BucketHandlers buckets,
    IPspsSettings settings,
    IDiagnosticContext diagnostics,
    ILogger<S3Router> log)
{
    public async Task HandleAsync(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);

        var requestId = http.TraceIdentifier;
        S3Headers.Apply(http.Response, requestId);

        var (bucket, key) = S3RequestParser.ResolveBucketAndKey(
            http.Request, settings.Current.S3.VirtualHostBase);
        var resource = bucket is null ? "/" : key.Length == 0 ? $"/{bucket}" : $"/{bucket}/{key}";

        // Bucket, but never the key: FS §14 keys are user data and DS §13 keeps them out of the log.
        diagnostics.Set("S3Bucket", bucket);

        try
        {
            var verified = await verifier
                .VerifyAsync(S3RequestParser.CreateView(http.Request), http.RequestAborted)
                .ConfigureAwait(false);

            if (S3Auth.Failure(verified, resource) is { } failure)
            {
                await S3ErrorWriter.WriteAsync(http, failure, http.RequestAborted).ConfigureAwait(false);
                return;
            }

            var operation = Resolve(http.Request, bucket, key);
            diagnostics.Set("S3Op", operation.ToString());

            var principal = verified.Principal!;
            if (!S3Auth.Allows(principal, RequiredScope(operation)))
            {
                throw new S3Exception(403, "AccessDenied", "Access Denied", resource);
            }

            RejectUnaddressableBucket(operation, bucket, resource);

            var body = await auth
                .OpenBodyAsync(http, verified.Parsed!, http.RequestAborted)
                .ConfigureAwait(false);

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

            await DispatchAsync(operation, context).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
        {
            // The client is gone; there is nobody left to answer.
        }
        catch (Exception ex)
        {
            var error = S3ErrorMapper.Map(ex, resource);

            if (error.Status >= StatusCodes.Status500InternalServerError)
            {
                // The client is told only the code; the detail — a provider path, a stack — stays in the log
                // under the request id it was given, exactly as PspsExceptionHandler does for REST.
                log.LogError(ex, "S3 request {RequestId} failed with {Code}", requestId, error.Code);
            }

            await S3ErrorWriter.WriteAsync(http, error, http.RequestAborted).ConfigureAwait(false);
        }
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

        if (query.ContainsKey("lifecycle") || query.ContainsKey("cors") || query.ContainsKey("policy") ||
            query.ContainsKey("encryption") || query.ContainsKey("replication") || query.ContainsKey("website") ||
            query.ContainsKey("logging") || query.ContainsKey("notification") || query.ContainsKey("accelerate") ||
            query.ContainsKey("requestPayment") || query.ContainsKey("object-lock"))
        {
            return S3Operation.BucketSubresource;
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
                return S3Operation.UploadPart;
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
                return S3Operation.PutObject;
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
    /// everything else <c>rw</c>. An unimplemented operation is still scope-checked, so a <c>ro</c>
    /// credential is told <c>AccessDenied</c> rather than <c>NotImplemented</c> — refusing on authorisation
    /// before revealing what the server can do is the order S3 uses too.</summary>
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
        S3Operation.GetObjectTagging => ApiScope.Ro,
        _ => ApiScope.Rw,
    };

    /// <summary>Tasks 5–8 replace the <c>NotImplemented</c> arms below with their handlers; the resolution,
    /// authentication and error paths above them do not change.</summary>
    private Task DispatchAsync(S3Operation operation, S3Context ctx) => operation switch
    {
        S3Operation.ListBuckets => buckets.ListBucketsAsync(ctx),
        S3Operation.CreateBucket => buckets.CreateBucketAsync(ctx),
        S3Operation.HeadBucket => buckets.HeadBucketAsync(ctx),
        S3Operation.DeleteBucket => buckets.DeleteBucketAsync(ctx),
        S3Operation.GetBucketLocation => buckets.GetBucketLocationAsync(ctx),
        _ => throw new S3Exception(
            501,
            "NotImplemented",
            "A header or operation you provided implies functionality that is not implemented.",
            ctx.Resource),
    };
}

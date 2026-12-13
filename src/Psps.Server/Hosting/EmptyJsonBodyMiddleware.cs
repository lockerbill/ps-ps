namespace Psps.Server.Hosting;

/// <summary>Labels a <c>/v1</c> POST or PATCH that carries no <c>Content-Type</c> as
/// <c>application/json</c>, before routing looks at it.
///
/// <para>Several REST endpoints take a body whose every field has a default — <c>POST
/// /v1/partitions/{id}/rescan</c>, <c>POST /v1/trash/purge</c>, <c>POST /v1/integrity/scrub</c>, <c>POST
/// /v1/rebalance/plan|apply</c>, <c>PATCH /v1/config</c>, <c>POST /v1/trash/{id}/restore</c> — so "just do
/// the default thing" is a request with nothing in it, which is exactly what <c>curl -X POST</c> and most
/// HTTP clients send. Binding a JSON body parameter puts <c>application/json</c> on the route's
/// <c>IAcceptsMetadata</c>, and a request with no content type matches no such route: it fell through to the
/// S3 catch-all (DS §10.2) and came back as an XML document about signature algorithms, which tells a REST
/// caller nothing about the request they made.</para>
///
/// <para>Fixing it here rather than in each handler keeps every one of those routes able to bind its body
/// normally, and keeps the next optional-body endpoint from inheriting the bug. A request that DID send
/// something without labelling it is relabelled too, so it reaches the endpoint and is answered by the REST
/// error envelope (a 400 naming the JSON it is not) instead of by the S3 router. PUT is deliberately left
/// alone: that is the verb the upload paths use, and their body is a byte stream whose content type becomes
/// the file's own.</para></summary>
public sealed class EmptyJsonBodyMiddleware(RequestDelegate next)
{
    private const string Json = "application/json";

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var request = context.Request;

        if (string.IsNullOrEmpty(request.ContentType)
            && (HttpMethods.IsPost(request.Method) || HttpMethods.IsPatch(request.Method))
            && request.Path.StartsWithSegments("/v1", StringComparison.Ordinal))
        {
            request.ContentType = Json;
        }

        return next(context);
    }
}

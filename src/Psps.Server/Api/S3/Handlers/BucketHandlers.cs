using System.Globalization;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Server.Api.S3.Handlers;

/// <summary>The bucket half of the S3 surface (FS §14.1): a bucket <em>is</em> a top-level folder, so every
/// one of these is a thin translation of one <see cref="NamespaceService"/> call into S3's XML and status
/// codes. Nothing here validates a bucket name itself — <c>VirtualPath.Parse</c> already enforces the S3
/// bucket-name rules and the reserved-route list (ADR-0010), and its
/// <see cref="InvalidPathException"/> becomes <c>InvalidBucketName</c>.</summary>
public sealed class BucketHandlers(NamespaceService names)
{
    /// <summary>All volumes, ordered by name as S3 returns them. Buckets are few (a namespace has tens,
    /// not millions), so the whole root listing is paged through rather than truncated: <c>ListBuckets</c>
    /// has no continuation token to offer a client.</summary>
    public async Task ListBucketsAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var buckets = new List<Node>();
        string? cursor = null;
        do
        {
            var page = await names
                .ListAsync(VirtualPath.Root, new ListOptions(Recursive: false, cursor, Limit: 1000), ctx.Ct)
                .ConfigureAwait(false);

            buckets.AddRange(page.Items.Where(i => i.Node.Kind == NodeKind.Folder).Select(i => i.Node));
            cursor = page.NextCursor;
        }
        while (cursor is not null);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("ListAllMyBucketsResult", S3Xml.Ns);

                writer.WriteStartElement("Owner");
                S3Xml.Element(writer, "ID", "psps");
                S3Xml.Element(writer, "DisplayName", "psps");
                writer.WriteEndElement();

                writer.WriteStartElement("Buckets");
                foreach (var bucket in buckets.OrderBy(b => b.Name, StringComparer.Ordinal))
                {
                    writer.WriteStartElement("Bucket");
                    S3Xml.Element(writer, "Name", bucket.Name);
                    S3Xml.Element(writer, "CreationDate", Iso8601(bucket.CreatedAt));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();

                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Ruling (FS §14.3 lists <c>BucketAlreadyExists</c>): a second <c>CreateBucket</c> is 409, not
    /// the 200 real S3 gives an owner re-creating their own bucket in us-east-1. There is one account here,
    /// so the AWS behaviour would make the code unreachable, and a tool that creates a bucket before writing
    /// wants to know whether it was already there.</summary>
    public async Task CreateBucketAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var path = ctx.BucketPath();

        if (await ExistsAsync(path, ctx.Ct).ConfigureAwait(false))
        {
            throw new S3Exception(
                409,
                "BucketAlreadyExists",
                "The requested bucket name is not available. The bucket namespace is shared by all users of the system.",
                ctx.Resource);
        }

        await names.EnsureFolderAsync(path, ctx.Ct).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.Headers.Location = "/" + ctx.Bucket;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>Existence only; a HEAD carries no body, so 200 or 404 is the whole answer.</summary>
    public async Task HeadBucketAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatBucketAsync(ctx).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>Only an empty bucket can go — and "empty" is measured in <em>objects</em>, not in nodes: a
    /// bucket holds no objects once no live file is left under it (FS §14.1). The folder nodes a client's
    /// uploads created along the way are not objects it can see or delete (a marker delete leaves the prefix
    /// alone while keys are under it, see <c>ObjectHandlers.DeleteOneAsync</c>), so making the client
    /// responsible for them would leave every emptied bucket undeletable — which is exactly what
    /// <c>aws s3 rb --force</c> and <c>rclone purge</c> ran into.
    ///
    /// <para>They go with the volume instead, inside <see cref="NamespaceService.DeleteVolumeIfNoFilesAsync"/>:
    /// the emptiness test and the row deletes are one transaction, so a file that appears while this handler
    /// is working — an upload, or a multipart completing — is seen by the re-check and makes the whole delete
    /// <c>BucketNotEmpty</c> instead of being destroyed by it. That is the difference from a check here
    /// followed by a recursive delete, which had a full paged subtree walk of a window and is the shape
    /// <c>rclone purge</c> and <c>aws s3 rb --force</c> both drive. No provider object is deleted on this
    /// path at all.</para></summary>
    public async Task DeleteBucketAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatBucketAsync(ctx).ConfigureAwait(false);

        try
        {
            await names.DeleteVolumeIfNoFilesAsync(ctx.BucketPath(), ctx.Ct).ConfigureAwait(false);
        }
        catch (ConflictException)
        {
            throw new S3Exception(
                409,
                "BucketNotEmpty",
                "The bucket you tried to delete is not empty.",
                ctx.Resource);
        }

        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>An empty <c>LocationConstraint</c>, which is how S3 spells us-east-1. Every psps partition
    /// is reachable from the one endpoint, so there is no second region to report.</summary>
    public async Task GetBucketLocationAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatBucketAsync(ctx).ConfigureAwait(false);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("LocationConstraint", S3Xml.Ns);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Confirms the bucket exists and is a folder. A file cannot sit at volume depth (a path of
    /// depth 1 is always a folder), so the kind check is a guard, not a branch anything reaches.</summary>
    private async Task StatBucketAsync(S3Context ctx)
    {
        var info = await names.StatAsync(ctx.BucketPath(), ctx.Ct).ConfigureAwait(false);

        if (info.Node.Kind != NodeKind.Folder)
        {
            throw new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", ctx.Resource);
        }
    }

    private async Task<bool> ExistsAsync(VirtualPath path, CancellationToken ct)
    {
        try
        {
            await names.StatAsync(path, ct).ConfigureAwait(false);
            return true;
        }
        catch (NotFoundException)
        {
            return false;
        }
    }

    /// <summary>The timestamp format every S3 XML document uses: UTC, milliseconds, <c>Z</c>.</summary>
    private static string Iso8601(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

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
    /// <para>They go with the volume instead: <c>recursive: true</c> over a subtree with no files removes
    /// the folder rows and, per partition that held one of the deleted files, asks the adapter to remove the
    /// now-empty provider directory — <c>IStorageAdapter.DeleteFolderIfEmptyAsync</c>, which on
    /// LocalFs is a non-recursive <c>Directory.Delete</c> guarded by an emptiness check and so can never
    /// remove an object. No file is deleted here: there is none left to delete, and this path is only
    /// reached once that has been established.</para></summary>
    public async Task DeleteBucketAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatBucketAsync(ctx).ConfigureAwait(false);

        var path = ctx.BucketPath();
        if (await HoldsAnObjectAsync(path, ctx.Ct).ConfigureAwait(false))
        {
            throw new S3Exception(
                409,
                "BucketNotEmpty",
                "The bucket you tried to delete is not empty.",
                ctx.Resource);
        }

        await names.DeleteAsync(path, recursive: true, ctx.Ct).ConfigureAwait(false);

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

    /// <summary>True as soon as one live file is found anywhere under <paramref name="path"/>. The subtree
    /// is paged rather than counted and the walk stops at the first file, so the usual answer costs one page
    /// — only a bucket that really is nothing but folders is walked to the end.</summary>
    private async Task<bool> HoldsAnObjectAsync(VirtualPath path, CancellationToken ct)
    {
        string? cursor = null;
        do
        {
            var page = await names
                .ListAsync(path, new ListOptions(Recursive: true, cursor, Limit: 1000), ct)
                .ConfigureAwait(false);

            if (page.Items.Any(i => i.Node.Kind == NodeKind.File))
            {
                return true;
            }

            cursor = page.NextCursor;
        }
        while (cursor is not null);

        return false;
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

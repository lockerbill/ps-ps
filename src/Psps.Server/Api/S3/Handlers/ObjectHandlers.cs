using System.Globalization;
using System.Xml;
using Microsoft.Extensions.Primitives;
using Psps.Core.Abstractions;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Streams;
using Psps.Server.Api.Rest;

namespace Psps.Server.Api.S3.Handlers;

/// <summary>The object half of the S3 surface (FS §14.1–14.3): <c>PutObject</c>, <c>GetObject</c>,
/// <c>HeadObject</c>, <c>CopyObject</c>, <c>DeleteObject</c> and <c>DeleteObjects</c>. Each is a translation
/// of one Core call into S3's headers, status codes and XML — the pipelines themselves (placement, hashing,
/// dedup, the commit seam) are the same ones the REST surface drives, so an object written through S3 and
/// one written through <c>PUT /v1/files/content</c> are indistinguishable afterwards.
///
/// <para>Nothing here buffers a body. <c>PutObject</c> streams <see cref="S3Context.Body"/> straight into
/// <see cref="UploadService.PutAsync"/> and <c>GetObject</c> copies the adapter's stream straight to the
/// response; the only body read into memory is a <c>DeleteObjects</c> document, which is bounded at 1000
/// keys.</para></summary>
public sealed class ObjectHandlers(
    NamespaceService names,
    UploadService uploads,
    DownloadService downloads,
    IPspsMetrics metrics,
    ILogger<ObjectHandlers> log)
{
    /// <summary>MD5 of nothing, quoted — the ETag S3 reports for a zero-byte object, which is what a folder
    /// marker is.</summary>
    private const string EmptyETag = "\"d41d8cd98f00b204e9800998ecf8427e\"";

    private const int MaxDeleteKeys = 1000;

    /// <summary>1 MiB: <see cref="MaxDeleteKeys"/> keys of the 1024-byte maximum a path can be (DS §3.1),
    /// plus room for the framing around them. A document larger than this is refused by the reader itself,
    /// which surfaces as <c>MalformedXML</c> like any other unparseable body.</summary>
    private const long MaxDeleteDocumentChars = 1024 * 1024;

    /// <summary>A single-shot upload (DS §6.1). The body is streamed to the partition placement picked, and
    /// nothing about the request is trusted until it has been: both the SHA-256 the client declared and its
    /// <c>Content-MD5</c> are checked by Core against what actually arrived, before the commit — so a
    /// rejected digest leaves whatever was already at the key untouched.
    ///
    /// <para>A key ending in <c>/</c> with an empty body is a directory marker (FS §14.1) and creates a
    /// folder node instead — that is how <c>aws s3 cp</c> and Cyberduck make a "folder".</para></summary>
    public async Task PutObjectAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        // First of all, before the bucket is looked up and before the key's shape is considered: a body whose
        // length nobody declared cannot be stored (there is nothing to reserve and no way to tell a truncated
        // upload from a complete one), and it cannot be waved through as a folder marker either — a chunked
        // PUT of "dir/" with no x-amz-decoded-content-length would otherwise silently create a folder and
        // discard whatever the client was sending.
        if (ctx.BodyLength is not { } length)
        {
            throw new LengthRequiredException("You must provide the Content-Length HTTP header.");
        }

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        var path = KeyPath(ctx);
        var meta = S3Tags.WithRequestTags(S3Metadata.Read(ctx.Request, ctx.Resource), ctx.Request, ctx.Resource);

        if (ctx.Key.EndsWith('/'))
        {
            await PutFolderMarkerAsync(ctx, path, length).ConfigureAwait(false);
            return;
        }

        var expectedSha256 = ExpectedSha256(ctx);
        var expectedMd5 = DecodeDigest(ctx, "Content-MD5", 16, "InvalidDigest");

        var request = new PutRequest(
            path,
            ctx.Body,
            length,
            meta.ContentType,
            meta.Mtime,
            expectedSha256,
            S3Metadata.PartitionOverride(meta.UserMeta),
            // S3 spells "create only if absent" as If-None-Match: * (the conditional-write API).
            FailIfExists: ctx.Request.Headers.IfNoneMatch.Any(v => v == "*"),
            meta.UserMeta,
            expectedMd5);

        PutOutcome outcome;
        try
        {
            outcome = await uploads.PutAsync(request, ctx.Ct).ConfigureAwait(false);
        }
        catch (ConflictException ex)
        {
            // The mapper's default for ConflictException is BucketNotEmpty, which is nonsense for a key.
            throw new S3Exception(409, "InvalidRequest", ex.Message, ctx.Resource);
        }

        var blob = outcome.Node.Blob;

        if (blob is not null)
        {
            ctx.Response.Headers.ETag = blob.ETag;

            // Only when the client asked for it and Core verified it against the bytes that arrived.
            if (expectedSha256 is not null)
            {
                ctx.Response.Headers["x-amz-checksum-sha256"] = Base64Digest(blob.Sha256);
            }
        }

        if (outcome.Node.Partition is not null)
        {
            ctx.Response.Headers["X-Psps-Partition"] = outcome.Node.Partition.Name;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>The whole object, or one range of it, streamed from its partition. Conditionals first (a 304
    /// must not open a provider stream), then the range, then the transfer.</summary>
    public Task GetObjectAsync(S3Context ctx) => ReadAsync(ctx);

    /// <summary>Exactly <see cref="GetObjectAsync"/>'s headers with no body — including
    /// <c>Content-Length</c>, which is the whole point of a HEAD.</summary>
    public Task HeadObjectAsync(S3Context ctx) => ReadAsync(ctx);

    /// <summary>Server-side copy. <c>x-amz-metadata-directive: COPY</c> (the default) carries the source's
    /// content type and metadata over; <c>REPLACE</c> takes them from this request instead and nothing from
    /// the source. A copy onto the object's own key is only legal when it changes something — a metadata
    /// <c>REPLACE</c> or a tagging <c>REPLACE</c> — and then it is a pure index update: the bytes at the
    /// provider are already exactly right.
    ///
    /// <para>Tags follow their own directive, <c>x-amz-tagging-directive</c>, and the two are independent:
    /// the destination keeps the source's tag set unless that header says <c>REPLACE</c>, whatever the
    /// metadata directive is.</para></summary>
    public async Task CopyObjectAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        var to = KeyPath(ctx);
        var (from, fromIsMarkerKey) = CopySourcePath(ctx);
        var replace = MetadataDirective(ctx);

        NodeInfo source;
        try
        {
            source = await names.StatAsync(from, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            throw new S3Exception(404, "NoSuchKey", "The specified key does not exist.", "/" + from.Value.TrimStart('/'));
        }

        // The same two-way rule the read path applies (FS §14.1): a folder is only ever the source
        // "<key>/", and "<key>/" of a file names no object — VirtualPath drops the trailing empty segment,
        // so without this a copy could read a key no listing shows and no delete can remove.
        if (source.Node.Kind != NodeKind.File || source.Blob is null || fromIsMarkerKey)
        {
            throw new S3Exception(404, "NoSuchKey", "The specified key does not exist.", "/" + from.Value.TrimStart('/'));
        }

        S3Conditional.CheckCopySource(ctx.Request, source.Blob.ETag, source.Node.Mtime, ctx.Resource);

        // Read before the self-copy guard, because replacing the tag set is by itself a legitimate reason to
        // copy an object onto its own key: S3 refuses a self-copy only when the request changes nothing.
        var replaceTags = TaggingDirective(ctx);

        var self = from.Equals(to);
        if (self && !replace && !replaceTags)
        {
            throw new S3Exception(
                400,
                "InvalidRequest",
                "This copy request is illegal because it is trying to copy an object to itself without " +
                "changing the object's metadata, storage class, website redirect location or encryption attributes.",
                ctx.Resource);
        }

        var sourceMeta = S3Metadata.Deserialize(source.Node.UserMetaJson);

        var meta = replace
            ? ReplacementMeta(ctx)
            : new NodeMeta(null, null, sourceMeta);

        // The two directives are independent, as they are on S3: x-amz-metadata-directive says nothing about
        // the tags, so a metadata REPLACE still carries the source's tag set over. Only
        // x-amz-tagging-directive: REPLACE changes it, to this request's x-amz-tagging — or, with no such
        // header, to nothing at all, the same way a metadata REPLACE with no x-amz-meta-* clears metadata.
        IReadOnlyList<KeyValuePair<string, string>> tags;
        if (replaceTags)
        {
            tags = S3Tags.Decode(ctx.Request.Headers[S3Tags.Header].ToString());
            S3Tags.Validate(tags, ctx.Resource);
        }
        else
        {
            tags = S3Tags.Read(sourceMeta);
        }

        if (replaceTags || tags.Count > 0)
        {
            meta = meta with { UserMeta = S3Tags.Apply(meta.UserMeta, tags).UserMeta };

            // FS §14.3's 2 KiB is over what the node ENDS UP holding, so it is re-checked here and not only
            // as the request's own x-amz-meta-* headers were read: the encoded tag set did not exist then,
            // and a metadata REPLACE that fits on its own can still be pushed over by the source's tags.
            // The code names whichever directive brought the overflow, exactly as the two write paths do —
            // a tagging REPLACE is a tagging request and answers InvalidTag, anything else MetadataTooLarge.
            S3Metadata.EnsureWithinCap(
                meta.UserMeta,
                replaceTags ? "InvalidTag" : "MetadataTooLarge",
                replaceTags
                    ? "The tag set you specified does not fit within the object's metadata limit."
                    : "Your metadata headers exceed the maximum allowed metadata size.",
                ctx.Resource);
        }

        NodeInfo result;
        if (self)
        {
            // Index-only (DS §10.2): the object is already in place, so re-uploading it would be pure waste.
            result = await names.UpdateMetaAsync(to, meta, ctx.Ct).ConfigureAwait(false);
        }
        else
        {
            try
            {
                // An S3 key always names an object, never a folder, so this copy is always the synchronous
                // single-file one — `CopyObject` can never become a folder-copy job.
                var copied = await names.CopyAsync(from, to, overwrite: true, ctx.Ct).ConfigureAwait(false);
                result = copied.Node
                    ?? throw new S3Exception(409, "InvalidRequest", $"'{from}' is not an object.", ctx.Resource);
            }
            catch (ConflictException ex)
            {
                throw new S3Exception(409, "InvalidRequest", ex.Message, ctx.Resource);
            }

            // NamespaceService.CopyAsync carries the content type and mtime over but not the metadata set,
            // and a REPLACE has to overwrite all three — so unless there is nothing at all to say (a COPY of
            // an object that carries no metadata), the copy finishes with one index write.
            if (replace || meta.UserMeta is not null)
            {
                result = await names.UpdateMetaAsync(to, meta, ctx.Ct).ConfigureAwait(false);
            }
        }

        var etag = result.Blob?.ETag ?? EmptyETag;
        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("CopyObjectResult", S3Xml.Ns);
                S3Xml.Element(writer, "LastModified", Iso8601(result.Node.Mtime));
                S3Xml.Element(writer, "ETag", etag);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>204 whether or not the key was there: S3 has no "not found" for a delete, because a client
    /// that retries a delete it already made must not be told the second one failed.</summary>
    public async Task DeleteObjectAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        await DeleteOneAsync(KeyPath(ctx), ctx.Key.EndsWith('/'), ctx).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>Up to 1000 keys in one request. Every key gets its own result line, so one failure does not
    /// hide the rest; <c>Quiet</c> drops the successes and leaves only the failures.</summary>
    public async Task DeleteObjectsAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        var (keys, quiet) = await ReadDeleteRequestAsync(ctx).ConfigureAwait(false);

        var deleted = new List<string>(keys.Count);
        var failed = new List<(string Key, string Code, string Message)>();

        foreach (var key in keys)
        {
            try
            {
                await DeleteOneAsync(ObjectPath(ctx, key), key.EndsWith('/'), ctx).ConfigureAwait(false);
                deleted.Add(key);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var error = S3ErrorMapper.Map(ex, $"/{ctx.Bucket}/{key}");
                log.LogWarning(
                    ex,
                    "S3 DeleteObjects on {S3Bucket} could not delete one key for request {RequestId}: {Code}",
                    ctx.Bucket,
                    ctx.RequestId,
                    error.Code);
                failed.Add((key, error.Code, error.Message));
            }
        }

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("DeleteResult", S3Xml.Ns);

                if (!quiet)
                {
                    foreach (var key in deleted)
                    {
                        writer.WriteStartElement("Deleted");
                        S3Xml.Element(writer, "Key", key);
                        writer.WriteEndElement();
                    }
                }

                foreach (var (key, code, message) in failed)
                {
                    writer.WriteStartElement("Error");
                    S3Xml.Element(writer, "Key", key);
                    S3Xml.Element(writer, "Code", code);
                    S3Xml.Element(writer, "Message", message);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    private async Task PutFolderMarkerAsync(S3Context ctx, VirtualPath path, long length)
    {
        if (length != 0)
        {
            throw new S3Exception(
                400,
                "InvalidRequest",
                "A key that ends in '/' names a folder and must be written with an empty body.",
                ctx.Resource);
        }

        try
        {
            await names.EnsureFolderAsync(path, ctx.Ct).ConfigureAwait(false);
        }
        catch (ConflictException ex)
        {
            throw new S3Exception(409, "InvalidRequest", ex.Message, ctx.Resource);
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.Headers.ETag = EmptyETag;
        ctx.Response.ContentLength = 0;
    }

    private async Task ReadAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var path = KeyPath(ctx);

        NodeInfo info;
        try
        {
            info = await names.StatAsync(path, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            throw await MissingAsync(ctx).ConfigureAwait(false);
        }

        var node = info.Node;

        // FS §14.1: a folder is the object "<key>/" and nothing else, and the two spellings are exclusive in
        // BOTH directions — the bare key of a folder names no object, and the marker key of a file names no
        // object either (VirtualPath.TryParse drops the trailing empty segment, so "file.txt/" would
        // otherwise resolve to the file). This is not cosmetic: rclone probes a remote path with HEAD to
        // decide file-versus-directory, and the listing and the delete already agree with this rule, so a
        // read that did not would answer for a key nothing else admits exists.
        if ((node.Kind != NodeKind.File) != ctx.Key.EndsWith('/'))
        {
            // The bucket is known to exist: the path resolved to a node inside it.
            throw new S3Exception(404, "NoSuchKey", "The specified key does not exist.", ctx.Resource);
        }

        var blob = info.Blob;
        var etag = blob?.ETag ?? EmptyETag;
        var size = blob?.Size ?? 0;

        if (S3Conditional.NotModified(ctx.Request, etag, node.Mtime, ctx.Resource))
        {
            ctx.Response.StatusCode = StatusCodes.Status304NotModified;
            ctx.Response.Headers.ETag = etag;
            ctx.Response.Headers.LastModified = HttpDate(node.Mtime);
            return;
        }

        var start = 0L;
        var end = size - 1;
        var isPartial = false;

        if (RangeHeader.TryParse(ctx.Request.Headers.Range, out var rangeStart, out var rangeEnd, out var suffix))
        {
            if (suffix is { } n)
            {
                start = size - Math.Min(n, size);
                end = size - 1;
            }
            else
            {
                start = rangeStart!.Value;
                end = rangeEnd ?? size - 1;
            }

            if (start < 0 || start >= size || end < start)
            {
                throw new S3Exception(
                    416,
                    "InvalidRange",
                    "The requested range is not satisfiable",
                    ctx.Resource,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["ActualObjectSize"] = size.ToString(CultureInfo.InvariantCulture) });
            }

            end = Math.Min(end, size - 1);
            isPartial = true;
        }

        var length = size == 0 ? 0 : end - start + 1;

        // A HEAD is answered from the index alone, and a folder marker has no content to open.
        if (HttpMethods.IsHead(ctx.Request.Method) || blob is null)
        {
            WriteObjectHeaders(ctx, info, etag, length, isPartial, start, end, size);
            return;
        }

        // The download is opened BEFORE a single response header is set. OpenAsync is what discovers that the
        // partition is unavailable, rate-limited or broken, and S3ErrorWriter only overwrites the status, the
        // Content-Type and the Content-Length — so headers set first would ride out on the 503/502 and tell
        // the client the read succeeded (an ETag, a Content-Range, the object's whole metadata set).
        var range = isPartial ? new ByteRange(start, end) : (ByteRange?)null;
        var result = await downloads.OpenAsync(path, range, ctx.Ct).ConfigureAwait(false);
        await using (result.ConfigureAwait(false))
        {
            WriteObjectHeaders(ctx, info, etag, length, isPartial, start, end, size);

            try
            {
                await ContentStreaming.CopyCountingAsync(result.Content, ctx.Response.Body, metrics, result.Node.Partition?.Name, ctx.Ct)
                    .ConfigureAwait(false);
            }
            catch (TruncatedContentException ex)
            {
                // Content-Length is already on the wire, so a short body would look like a complete one to
                // the client. Killing the connection is the only honest signal left.
                log.LogError(
                    ex,
                    "S3 GetObject on {S3Bucket} for request {RequestId}: the adapter stream ended early; aborting",
                    ctx.Bucket,
                    ctx.RequestId);
                ctx.Http.Abort();
            }
        }
    }

    /// <summary>Every header and the status of a successful read, in one place — called only once the answer
    /// is certain to be that read (see <see cref="ReadAsync"/>), never before.</summary>
    private static void WriteObjectHeaders(
        S3Context ctx,
        NodeInfo info,
        string etag,
        long length,
        bool isPartial,
        long start,
        long end,
        long size)
    {
        ApplyObjectHeaders(ctx, info, etag, length, isPartial);

        if (isPartial)
        {
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{size}";
        }

        ctx.Response.StatusCode = isPartial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
    }

    private static void ApplyObjectHeaders(S3Context ctx, NodeInfo info, string etag, long length, bool isPartial)
    {
        var response = ctx.Response;
        var query = ctx.Request.Query;

        response.ContentType = Override(query, "response-content-type")
            ?? info.Node.ContentType
            ?? S3Metadata.DefaultContentType;
        response.ContentLength = length;
        response.Headers.ETag = etag;
        response.Headers.LastModified = HttpDate(info.Node.Mtime);
        response.Headers.AcceptRanges = "bytes";

        // Presigned download URLs carry these so a browser saves the file under the name the link chose.
        SetIfPresent(response, "Content-Disposition", Override(query, "response-content-disposition"));
        SetIfPresent(response, "Content-Encoding", Override(query, "response-content-encoding"));
        SetIfPresent(response, "Content-Language", Override(query, "response-content-language"));
        SetIfPresent(response, "Cache-Control", Override(query, "response-cache-control"));
        SetIfPresent(response, "Expires", Override(query, "response-expires"));

        S3Metadata.Write(response, info.Node.UserMetaJson);

        // The checksum is only reported when asked for, exactly as S3 does: it costs a header on every
        // object read otherwise, and most clients ignore it.
        //
        // Never on a 206. The digest psps holds is the WHOLE object's, so putting it on a partial response
        // tells the client to validate bytes it did not receive — which is precisely what a client that
        // asked for the checksum will then do, and fail. aws-cli downloads anything over 8 MiB in ranges,
        // so this made `aws s3 cp` of a large object impossible.
        if (!isPartial &&
            info.Blob is not null &&
            string.Equals(ctx.Request.Headers["x-amz-checksum-mode"].ToString(), "ENABLED", StringComparison.OrdinalIgnoreCase))
        {
            response.Headers["x-amz-checksum-sha256"] = Base64Digest(info.Blob.Sha256);
        }
    }

    /// <summary>Deletes one key. S3's delete is idempotent — a key that is not there is a silent success —
    /// and FS §14.1's two spellings decide what "there" means: <c>"&lt;key&gt;"</c> names the file and
    /// <c>"&lt;key&gt;/"</c> names the folder marker, so each spelling is a no-op against the other kind.
    ///
    /// <para>Deleting a marker whose folder still has keys under it is a success that changes nothing: on S3
    /// a directory marker is an ordinary object and removing it says nothing about the prefix, which goes on
    /// existing for as long as something is under it. Without that, <c>aws s3 rb --force</c> — which deletes
    /// every listed key, markers included, and then removes the bucket — could never empty a
    /// bucket.</para></summary>
    private async Task DeleteOneAsync(VirtualPath path, bool markerKey, S3Context ctx)
    {
        NodeInfo info;
        try
        {
            info = await names.StatAsync(path, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // Deleting what is not there is what the caller asked for.
            return;
        }

        var isFolder = info.Node.Kind != NodeKind.File;
        if (isFolder != markerKey)
        {
            // The other spelling: the object this key names does not exist.
            return;
        }

        try
        {
            await names.DeleteAsync(path, recursive: false, permanent: false, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // Deleted underneath us between the stat and here; the caller's outcome is the same either way.
        }
        catch (ConflictException) when (isFolder)
        {
            // The folder still has children, so the prefix stays. Nothing to change and nothing to report.
        }
        catch (ConflictException ex)
        {
            throw new S3Exception(409, "InvalidRequest", ex.Message, ctx.Resource);
        }
    }

    /// <summary>Parses a <c>&lt;Delete&gt;</c> document, streamed with <see cref="XmlReader"/>. Two separate
    /// bounds keep a hostile body from becoming unbounded memory: <see cref="MaxDeleteKeys"/> caps how many
    /// keys are collected, and <see cref="MaxDeleteDocumentChars"/> caps the document itself, which is what
    /// stops one enormous <c>&lt;Key&gt;</c> (or a megabyte of whitespace between two of them) from ever
    /// reaching the key counter. External entities and DTDs are refused outright.</summary>
    private static async Task<(List<string> Keys, bool Quiet)> ReadDeleteRequestAsync(S3Context ctx)
    {
        var settings = new XmlReaderSettings
        {
            Async = true,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxDeleteDocumentChars,
            XmlResolver = null,
            CloseInput = false,
        };

        var keys = new List<string>();
        var quiet = false;

        try
        {
            using var reader = XmlReader.Create(ctx.Body, settings);
            while (await reader.ReadAsync().ConfigureAwait(false))
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "Quiet":
                        quiet = string.Equals(
                            await reader.ReadElementContentAsStringAsync().ConfigureAwait(false),
                            "true",
                            StringComparison.OrdinalIgnoreCase);
                        break;

                    case "Key":
                        var key = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        if (key.Length > 0)
                        {
                            keys.Add(key);
                        }

                        if (keys.Count > MaxDeleteKeys)
                        {
                            throw new S3Exception(
                                400,
                                "MalformedXML",
                                $"The XML you provided was not well-formed: at most {MaxDeleteKeys} keys may be deleted in one request.",
                                ctx.Resource);
                        }

                        break;
                }
            }
        }
        catch (XmlException)
        {
            // The parser's own message names byte offsets in the client's document; the S3 code is the
            // whole answer a client can act on.
            throw new S3Exception(
                400,
                "MalformedXML",
                "The XML you provided was not well-formed or did not validate against our published schema.",
                ctx.Resource);
        }

        if (keys.Count == 0)
        {
            throw new S3Exception(
                400,
                "MalformedXML",
                "The XML you provided was not well-formed: no keys to delete.",
                ctx.Resource);
        }

        return (keys, quiet);
    }

    /// <summary>The <c>x-amz-copy-source</c> path, as <c>/bucket/key</c> or <c>bucket/key</c>, percent-decoded
    /// and with any <c>?versionId=</c> dropped (there is no versioning, so the only id that can be asked for
    /// is <c>null</c>). The flag says whether the source key was written in the folder-marker spelling, which
    /// the path itself cannot record: <see cref="VirtualPath.TryParse"/> drops the trailing empty
    /// segment.</summary>
    private static (VirtualPath Path, bool IsMarkerKey) CopySourcePath(S3Context ctx)
    {
        var raw = ctx.Request.Headers["x-amz-copy-source"].ToString();
        if (string.IsNullOrWhiteSpace(raw))
        {
            throw new S3Exception(400, "InvalidArgument", "x-amz-copy-source is required.", ctx.Resource);
        }

        var mark = raw.IndexOf('?', StringComparison.Ordinal);
        if (mark >= 0)
        {
            raw = raw[..mark];
        }

        var decoded = Uri.UnescapeDataString(raw);
        if (!decoded.StartsWith('/'))
        {
            decoded = "/" + decoded;
        }

        if (!VirtualPath.TryParse(decoded, out var path, out _) || path.Depth < 2)
        {
            throw new S3Exception(
                400, "InvalidArgument", "The x-amz-copy-source you specified is not valid.", ctx.Resource);
        }

        return (path, decoded.EndsWith('/'));
    }

    /// <summary>True for <c>REPLACE</c>, false for <c>COPY</c> or an absent header. Anything else is refused
    /// rather than silently read as <c>COPY</c>, which would lose the metadata the client meant to set.</summary>
    private static bool MetadataDirective(S3Context ctx)
    {
        var directive = ctx.Request.Headers["x-amz-metadata-directive"].ToString();

        if (string.IsNullOrEmpty(directive) || string.Equals(directive, "COPY", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(directive, "REPLACE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        throw new S3Exception(
            400, "InvalidArgument", "The metadata directive specified is invalid.", ctx.Resource);
    }

    /// <summary>True for a <c>x-amz-tagging-directive: REPLACE</c>, false for <c>COPY</c> or an absent
    /// header — which is the S3 default and means the destination keeps the SOURCE's tags, whatever
    /// <c>x-amz-metadata-directive</c> says. Anything else is refused rather than read as <c>COPY</c>,
    /// exactly as <see cref="MetadataDirective"/> does.</summary>
    private static bool TaggingDirective(S3Context ctx)
    {
        var directive = ctx.Request.Headers["x-amz-tagging-directive"].ToString();

        if (string.IsNullOrEmpty(directive) || string.Equals(directive, "COPY", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(directive, "REPLACE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        throw new S3Exception(
            400, "InvalidArgument", "The tagging directive specified is invalid.", ctx.Resource);
    }

    /// <summary>The metadata a <c>REPLACE</c> writes. The set is never null, so a <c>REPLACE</c> carrying no
    /// <c>x-amz-meta-*</c> at all CLEARS whatever the destination had rather than leaving it in place.</summary>
    private static NodeMeta ReplacementMeta(S3Context ctx)
    {
        var meta = S3Metadata.Read(ctx.Request, ctx.Resource);

        return meta with { UserMeta = meta.UserMeta ?? new Dictionary<string, string>(StringComparer.Ordinal) };
    }

    /// <summary>The 404 for a key that is not there: <c>NoSuchBucket</c> when the bucket itself is missing,
    /// <c>NoSuchKey</c> otherwise. Only reached on the failure path, so the extra index read costs a request
    /// that was going to fail anyway.</summary>
    private async Task<S3Exception> MissingAsync(S3Context ctx)
    {
        return await BucketExistsAsync(ctx).ConfigureAwait(false)
            ? new S3Exception(404, "NoSuchKey", "The specified key does not exist.", ctx.Resource)
            : new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", ctx.Resource);
    }

    /// <summary>Every write refuses outright when the bucket is not there: without this an upload would
    /// happily create the volume on its way to creating the key's parents, and S3 clients rely on
    /// <c>NoSuchBucket</c> to tell them to create it first.</summary>
    private async Task RequireBucketAsync(S3Context ctx)
    {
        if (!await BucketExistsAsync(ctx).ConfigureAwait(false))
        {
            throw new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", ctx.Resource);
        }
    }

    private async Task<bool> BucketExistsAsync(S3Context ctx)
    {
        try
        {
            var bucket = await names.StatAsync(ctx.BucketPath(), ctx.Ct).ConfigureAwait(false);
            return bucket.Node.Kind == NodeKind.Folder;
        }
        catch (NotFoundException)
        {
            return false;
        }
    }

    private static VirtualPath KeyPath(S3Context ctx) => ObjectPath(ctx, ctx.Key);

    private static VirtualPath ObjectPath(S3Context ctx, string key)
    {
        if (key.Length == 0)
        {
            throw new S3Exception(400, "InvalidArgument", "A key is required.", ctx.Resource);
        }

        return VirtualPath.Parse($"/{ctx.Bucket}/{key}");
    }

    /// <summary><c>x-amz-checksum-sha256</c> is base64 of the 32 digest bytes on the wire and lower-case hex
    /// everywhere inside psps, which is the form <see cref="PutRequest.ExpectedSha256"/> is compared in.</summary>
    private static string? ExpectedSha256(S3Context ctx) =>
        DecodeDigest(ctx, "x-amz-checksum-sha256", 32, "InvalidRequest");

    /// <summary><paramref name="code"/> differs by header because S3 does: a malformed <c>Content-MD5</c> is
    /// <c>InvalidDigest</c>, a malformed checksum header is <c>InvalidRequest</c>.</summary>
    private static string? DecodeDigest(S3Context ctx, string header, int bytes, string code)
    {
        var value = ctx.Request.Headers[header].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (!TryFromBase64(value, bytes, out var digest))
        {
            throw new S3Exception(400, code, $"Value for {header} header is invalid.", ctx.Resource);
        }

        return Convert.ToHexStringLower(digest);
    }

    private static bool TryFromBase64(string value, int expectedBytes, out byte[] digest)
    {
        digest = new byte[expectedBytes];
        return Convert.TryFromBase64String(value, digest, out var written) && written == expectedBytes;
    }

    private static string Base64Digest(string hex) => Convert.ToBase64String(Convert.FromHexString(hex));

    private static string? Override(IQueryCollection query, string name) =>
        query.TryGetValue(name, out var value) && !StringValues.IsNullOrEmpty(value) ? value.ToString() : null;

    private static void SetIfPresent(HttpResponse response, string name, string? value)
    {
        if (value is not null)
        {
            response.Headers[name] = value;
        }
    }

    private static string HttpDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);

    private static string Iso8601(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

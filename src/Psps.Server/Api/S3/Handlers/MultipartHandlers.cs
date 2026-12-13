using System.Globalization;
using System.Xml;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Domain;
using Psps.Core.Errors;
using Psps.Core.Paths;
using Psps.Core.Services;
using Psps.Core.Time;

namespace Psps.Server.Api.S3.Handlers;

/// <summary>S3 multipart uploads (FS §14.1, DS §6.2–6.3). Every operation is a translation of one
/// <see cref="UploadSessionService"/> call: the same sessions, the same strictly ordered forwarding, the
/// same bounded part buffer and the same commit seam the REST resumable uploads use. An object assembled
/// from S3 parts is an ordinary file afterwards, with the composite ETag of FS §6.4.
///
/// <para>A session is addressed by the opaque <c>uploadId</c> the create handed out, never by its internal
/// id, and only S3 sessions have one — a REST resumable upload is invisible here, and an S3 one is invisible
/// to <c>/v1/uploads</c>. Ownership beyond that is not checked: psps is single-user, so any S3 credential
/// with the right scope may act on any S3 upload.</para>
///
/// <para>Nothing here buffers a body. A part is streamed straight from <see cref="S3Context.Body"/> into the
/// session; the only documents read into memory are the bounded XML ones.</para></summary>
public sealed class MultipartHandlers(
    NamespaceService names,
    UploadSessionService sessions,
    DownloadService downloads,
    IClock clock)
{
    /// <summary>S3's own ceiling, and what <see cref="UploadSessionService"/> enforces per part.</summary>
    private const int MaxParts = UploadSessionService.S3MaxPartNumber;

    /// <summary>1 MiB: <see cref="MaxParts"/> parts of a part number, a 32-byte hex ETag and their framing
    /// is well under this. Kestrel puts no limit on the body, and <see cref="MaxParts"/> alone would not
    /// stop one enormous <c>&lt;ETag&gt;</c> — or a megabyte of junk before the first <c>&lt;/Part&gt;</c> —
    /// from becoming an unbounded string, so the reader refuses the document itself, which surfaces as
    /// <c>MalformedXML</c> like any other unparseable body.</summary>
    private const long MaxCompleteDocumentChars = 1024 * 1024;

    private const int MaxListParts = 1000;

    private const int MaxListUploads = 1000;

    private const string StorageClass = "STANDARD";

    /// <summary>The two S3 codes <c>UploadSessionService</c> spells as a message prefix.</summary>
    private static readonly string[] SizeCodes = ["EntityTooSmall", "EntityTooLarge"];

    /// <summary><c>POST /{bucket}/{key}?uploads</c>. Opens the session — which places the object and opens
    /// the provider's own session as its pre-flight, so a partition that refuses on capacity still falls
    /// back here rather than at the first part — and hands back the id every later request carries.</summary>
    public async Task CreateMultipartUploadAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        var path = KeyPath(ctx);

        // Tags fold in exactly as they do on PutObject: an x-amz-tagging on the create belongs to the object
        // the session will produce, and dropping it here would mean the same request kept its tags for a
        // small file and lost them for a large one.
        var meta = S3Tags.WithRequestTags(S3Metadata.Read(ctx.Request, ctx.Resource), ctx.Request, ctx.Resource);

        var status = await sessions.BeginAsync(
            new BeginUploadRequest(
                path,
                // A multipart upload never declares a total length, so nothing is reserved (FS §5.5).
                Size: null,
                ExpectedSha256: ChecksumSha256(ctx),
                meta.ContentType,
                meta.Mtime,
                S3Metadata.PartitionOverride(meta.UserMeta),
                // S3 has no "create only if absent" on a multipart create; the overwrite is decided here and
                // re-checked at complete time against whatever is there by then.
                Overwrite: true,
                ctx.Principal.CredentialId,
                UploadSessionService.KindS3,
                meta.UserMeta),
            ctx.Ct).ConfigureAwait(false);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("InitiateMultipartUploadResult", S3Xml.Ns);
                S3Xml.Element(writer, "Bucket", ctx.Bucket);
                S3Xml.Element(writer, "Key", ctx.Key);
                S3Xml.Element(writer, "UploadId", status.S3UploadId);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary><c>PUT /{bucket}/{key}?partNumber=n&amp;uploadId=…</c>. The part is forwarded in order, or
    /// buffered behind the gap it arrived ahead of; when the buffer cannot take it the session raises
    /// <c>PartOutOfOrder</c>, which the mapper answers with <c>503 SlowDown</c> — S3's "retry this part"
    /// (DS §6.3, ADR-0014).</summary>
    public async Task UploadPartAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var status = await LookupAsync(ctx).ConfigureAwait(false);
        var partNumber = PartNumber(ctx);

        if (ctx.BodyLength is not { } length)
        {
            throw new LengthRequiredException("You must provide the Content-Length HTTP header.");
        }

        PartOutcome outcome;
        try
        {
            outcome = await sessions.WritePartAsync(status.UploadId, partNumber, ctx.Body, length, ctx.Ct)
                .ConfigureAwait(false);
        }
        catch (ValidationException ex) when (SizeError(ex, ctx) is { } sizeError)
        {
            throw sizeError;
        }

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.Headers.ETag = $"\"{outcome.Md5}\"";
        ctx.Response.ContentLength = 0;
    }

    /// <summary><c>PUT /{bucket}/{key}?partNumber=n&amp;uploadId=…</c> carrying <c>x-amz-copy-source</c>:
    /// the part is a byte range of an existing object instead of the request body (FS §14.2). The source is
    /// resolved, its <c>x-amz-copy-source-if-*</c> conditions checked (412, exactly as for <c>CopyObject</c>)
    /// and its range validated against the index before anything is read; then the range is streamed from
    /// its partition through <see cref="DownloadService"/> into the SAME
    /// <see cref="UploadSessionService.WritePartAsync(string, int, long, Func{CancellationToken, Task{Stream}}, CancellationToken)"/>
    /// an uploaded part goes through — forwarded in order and hashed, buffered behind a gap, or refused with
    /// <c>SlowDown</c> when the buffer cannot take it (DS §6.2–6.3). Nothing is buffered here, and no second
    /// hash of the bytes is ever taken.
    ///
    /// <para>The request's own body is ignored, as S3 ignores it. The conditions, the range and the bytes all
    /// refer to the one blob the stat resolved, so an object overwritten in between cannot have its new size
    /// checked and its old bytes copied, or the other way round. The part may wait a long time for its
    /// upload's lock after that stat, so <see cref="DownloadService.OpenAsync(NodeInfo, ByteRange?, CancellationToken)"/>
    /// re-reads the source before opening it (ADR-0034): a source deleted, purged or overwritten while the
    /// part waited is <c>NoSuchKey</c> naming the source, and nothing is read. A source whose bucket is not
    /// there is <c>NoSuchBucket</c> naming that bucket, at either point.</para></summary>
    public async Task UploadPartCopyAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var status = await LookupAsync(ctx).ConfigureAwait(false);
        var partNumber = PartNumber(ctx);

        var (from, fromIsMarkerKey) = S3CopySource.Path(ctx.Request, ctx.Resource);

        NodeInfo source;
        try
        {
            source = await names.StatAsync(from, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            throw await S3CopySource.MissingAsync(names, from, ctx.Ct).ConfigureAwait(false);
        }

        // FS §14.1's two-way rule, exactly as CopyObject applies it: a folder is never a copy source under
        // either spelling, and "<file>/" names no object.
        if (source.Node.Kind != NodeKind.File || source.Blob is not { } blob || fromIsMarkerKey)
        {
            throw NoSuchSourceKey(from);
        }

        S3Conditional.CheckCopySource(ctx.Request, blob.ETag, source.Node.Mtime, ctx.Resource);

        var range = S3CopySource.Range(ctx.Request, blob.Size, ctx.Resource);
        var length = range is { } r ? r.End!.Value - r.Start + 1 : blob.Size;

        PartOutcome outcome;
        try
        {
            outcome = await sessions.WritePartAsync(
                status.UploadId,
                partNumber,
                length,
                async ct =>
                {
                    // Opened by the session only once it holds the upload's lock and has accepted the part,
                    // which may be long after the stat above. OpenAsync re-reads the node and its blob first
                    // (ADR-0034), so a source deleted, purged or overwritten while this part waited is
                    // NoSuchKey naming the source, and nothing is read. The DownloadResult's only resource
                    // is its Content stream, which the session disposes.
                    try
                    {
                        var download = await downloads.OpenAsync(source, range, ct).ConfigureAwait(false);
                        return download.Content;
                    }
                    catch (Exception ex) when (ex is NotFoundException or BlobNotFoundException or StorageNotFoundException)
                    {
                        throw await S3CopySource.MissingAsync(names, from, ct).ConfigureAwait(false);
                    }
                },
                ctx.Ct).ConfigureAwait(false);
        }
        catch (ValidationException ex) when (SizeError(ex, ctx) is { } sizeError)
        {
            throw sizeError;
        }

        var lastModified = Iso8601(clock.UtcNow);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("CopyPartResult", S3Xml.Ns);
                S3Xml.Element(writer, "ETag", $"\"{outcome.Md5}\"");
                S3Xml.Element(writer, "LastModified", lastModified);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    private static S3Exception NoSuchSourceKey(VirtualPath from) =>
        new(404, "NoSuchKey", "The specified key does not exist.", "/" + from.Value.TrimStart('/'));

    /// <summary><c>GET /{bucket}/{key}?uploadId=…</c>. Buffered parts are reported alongside forwarded ones:
    /// both have been received, both carry the ETag the client can verify, and the difference is ours to
    /// worry about.</summary>
    public async Task ListPartsAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var status = await LookupAsync(ctx).ConfigureAwait(false);
        var all = await sessions.GetPartsAsync(status.UploadId, ctx.Ct).ConfigureAwait(false);

        var marker = IntQuery(ctx, "part-number-marker", 0, 0, MaxParts);
        var maxParts = IntQuery(ctx, "max-parts", MaxListParts, 0, MaxListParts);

        var page = all.Where(p => p.PartNumber > marker).Take(maxParts + 1).ToList();
        var truncated = page.Count > maxParts;
        if (truncated)
        {
            page.RemoveAt(page.Count - 1);
        }

        var lastModified = Iso8601(status.LastActivityAt);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("ListPartsResult", S3Xml.Ns);
                S3Xml.Element(writer, "Bucket", ctx.Bucket);
                S3Xml.Element(writer, "Key", ctx.Key);
                S3Xml.Element(writer, "UploadId", status.S3UploadId);
                S3Xml.Element(writer, "PartNumberMarker", Number(marker));
                S3Xml.Element(writer, "NextPartNumberMarker", Number(page.Count > 0 ? page[^1].PartNumber : marker));
                S3Xml.Element(writer, "MaxParts", Number(maxParts));
                S3Xml.Element(writer, "IsTruncated", truncated ? "true" : "false");
                S3Xml.Element(writer, "StorageClass", StorageClass);

                foreach (var part in page)
                {
                    writer.WriteStartElement("Part");
                    S3Xml.Element(writer, "PartNumber", Number(part.PartNumber));
                    S3Xml.Element(writer, "LastModified", lastModified);
                    S3Xml.Element(writer, "ETag", $"\"{part.Md5}\"");
                    S3Xml.Element(writer, "Size", Number(part.Size));
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary><c>GET /{bucket}?uploads</c>: the sessions still open under this bucket. REST resumable
    /// uploads are filtered out — they have no <c>uploadId</c> an S3 client could use.</summary>
    public async Task ListMultipartUploadsAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await RequireBucketAsync(ctx).ConfigureAwait(false);

        var prefix = ctx.Request.Query["prefix"].ToString();
        var keyMarker = ctx.Request.Query["key-marker"].ToString();
        var uploadIdMarker = ctx.Request.Query["upload-id-marker"].ToString();
        var maxUploads = IntQuery(ctx, "max-uploads", MaxListUploads, 0, MaxListUploads);

        var under = $"/{ctx.Bucket}/";
        var all = await sessions.ListAllAsync(ctx.Ct).ConfigureAwait(false);

        var candidates = all
            .Where(u => string.Equals(u.Kind, UploadSessionService.KindS3, StringComparison.Ordinal))
            .Where(u => u.S3UploadId is not null)
            .Where(u => u.Path.Value.StartsWith(under, StringComparison.Ordinal))
            .Select(u => (Key: u.Path.Value[under.Length..], UploadId: u.S3UploadId!, u.CreatedAt))
            .Where(u => prefix.Length == 0 || u.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Where(u => After(u.Key, u.UploadId, keyMarker, uploadIdMarker))
            .OrderBy(u => u.Key, StringComparer.Ordinal)
            .ThenBy(u => u.UploadId, StringComparer.Ordinal)
            .Take(maxUploads + 1)
            .ToList();

        var truncated = candidates.Count > maxUploads;
        if (truncated)
        {
            candidates.RemoveAt(candidates.Count - 1);
        }

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("ListMultipartUploadsResult", S3Xml.Ns);
                S3Xml.Element(writer, "Bucket", ctx.Bucket);
                S3Xml.Element(writer, "KeyMarker", keyMarker);
                S3Xml.Element(writer, "UploadIdMarker", uploadIdMarker);
                S3Xml.Element(writer, "NextKeyMarker", truncated && candidates.Count > 0 ? candidates[^1].Key : "");
                S3Xml.Element(
                    writer, "NextUploadIdMarker", truncated && candidates.Count > 0 ? candidates[^1].UploadId : "");
                S3Xml.Element(writer, "Prefix", prefix);
                S3Xml.Element(writer, "MaxUploads", Number(maxUploads));
                S3Xml.Element(writer, "IsTruncated", truncated ? "true" : "false");

                foreach (var upload in candidates)
                {
                    writer.WriteStartElement("Upload");
                    S3Xml.Element(writer, "Key", upload.Key);
                    S3Xml.Element(writer, "UploadId", upload.UploadId);
                    S3Xml.Element(writer, "Initiated", Iso8601(upload.CreatedAt));
                    S3Xml.Element(writer, "StorageClass", StorageClass);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary><c>POST /{bucket}/{key}?uploadId=…</c>. The client's part list is checked against what the
    /// session actually holds before anything is assembled, so a mismatch costs nothing and leaves the
    /// session open; then the session completes exactly as a REST one does (DS §6.1 steps 7-10).</summary>
    public async Task CompleteMultipartUploadAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var status = await LookupAsync(ctx).ConfigureAwait(false);
        var requested = await ReadCompleteRequestAsync(ctx).ConfigureAwait(false);
        var recorded = await sessions.GetPartsAsync(status.UploadId, ctx.Ct).ConfigureAwait(false);

        CheckPartList(ctx, requested, recorded, status.NextPart - 1);

        var expected = ChecksumSha256(ctx);

        PutOutcome outcome;
        try
        {
            outcome = await sessions.CompleteAsync(status.UploadId, expected, ctx.Ct).ConfigureAwait(false);
        }
        catch (PartOutOfOrderException ex)
        {
            // The mapper's default for this is SlowDown, which is the UploadPart answer. At complete time
            // it means a part the client claims to have sent never landed, and S3 calls that InvalidPart.
            throw new S3Exception(400, "InvalidPart", ex.Message, ctx.Resource);
        }
        catch (ValidationException ex) when (SizeError(ex, ctx) is { } sizeError)
        {
            throw sizeError;
        }
        catch (ConflictException ex)
        {
            // The mapper's default for ConflictException is BucketNotEmpty, which is nonsense for a key.
            throw new S3Exception(409, "InvalidRequest", ex.Message, ctx.Resource);
        }

        var blob = outcome.Node.Blob;
        var checksum = expected is not null && blob is not null
            ? Convert.ToBase64String(Convert.FromHexString(blob.Sha256))
            : null;

        if (checksum is not null)
        {
            ctx.Response.Headers["x-amz-checksum-sha256"] = checksum;
        }

        if (outcome.Node.Partition is not null)
        {
            ctx.Response.Headers["X-Psps-Partition"] = outcome.Node.Partition.Name;
        }

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("CompleteMultipartUploadResult", S3Xml.Ns);
                S3Xml.Element(writer, "Location", Location(ctx));
                S3Xml.Element(writer, "Bucket", ctx.Bucket);
                S3Xml.Element(writer, "Key", ctx.Key);
                S3Xml.Element(writer, "ChecksumSHA256", checksum);
                S3Xml.Element(writer, "ETag", blob?.ETag);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary><c>DELETE /{bucket}/{key}?uploadId=…</c>: abandon the provider session, drop the temporary
    /// object, the buffered parts, the reservation and the row.</summary>
    public async Task AbortMultipartUploadAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var status = await LookupAsync(ctx).ConfigureAwait(false);

        try
        {
            await sessions.AbortAsync(status.UploadId, ctx.Ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // Another request finished or aborted it between the lookup and here; the client asked for it
            // to be gone and it is.
        }

        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>The session behind this request's <c>uploadId</c>. Everything that means "this id is not
    /// usable here" — unknown, expired, torn down, a REST session that never had one, or one opened against
    /// a different key — is the same <c>NoSuchUpload</c> to an S3 client.
    ///
    /// <para>The bucket and key are part of the address, not decoration: an <c>uploadId</c> is only valid
    /// for the object it was created for, and a request that quotes the right id against the wrong key must
    /// not act on the session and then answer with the key it asked about.</para></summary>
    private async Task<UploadStatus> LookupAsync(S3Context ctx)
    {
        var uploadId = ctx.Request.Query["uploadId"].ToString();
        if (string.IsNullOrEmpty(uploadId))
        {
            throw new S3Exception(400, "InvalidArgument", "uploadId is required.", ctx.Resource);
        }

        UploadStatus status;
        try
        {
            status = await sessions.GetByS3UploadIdAsync(uploadId, ctx.Ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NotFoundException or UploadExpiredException or UploadCorruptedException)
        {
            throw NoSuchUpload(ctx);
        }

        if (!string.Equals(status.Kind, UploadSessionService.KindS3, StringComparison.Ordinal) ||
            !string.Equals(status.Path.Value, KeyPath(ctx).Value, StringComparison.Ordinal))
        {
            throw NoSuchUpload(ctx);
        }

        return status;
    }

    private static S3Exception NoSuchUpload(S3Context ctx) => new(
        404,
        "NoSuchUpload",
        "The specified multipart upload does not exist. The upload ID may be invalid, or the upload may " +
        "have been aborted or completed.",
        ctx.Resource);

    /// <summary>The client's <c>&lt;CompleteMultipartUpload&gt;</c> document against what the session holds
    /// (contracts): strictly ascending part numbers, exactly 1..<paramref name="forwarded"/> with no gaps,
    /// and every ETag equal to the MD5 recorded for that part. Quotes are optional and the hex is compared
    /// case-insensitively, because clients echo the ETag back in whatever form they stored it.</summary>
    private static void CheckPartList(
        S3Context ctx,
        IReadOnlyList<(int PartNumber, string ETag)> requested,
        IReadOnlyList<UploadPartInfo> recorded,
        int forwarded)
    {
        for (var i = 1; i < requested.Count; i++)
        {
            if (requested[i].PartNumber <= requested[i - 1].PartNumber)
            {
                throw new S3Exception(
                    400,
                    "InvalidPartOrder",
                    "The list of parts was not in ascending order. Parts must be ordered by part number.",
                    ctx.Resource);
            }
        }

        var md5s = recorded.ToDictionary(p => p.PartNumber, p => p.Md5);

        if (requested.Count != forwarded)
        {
            throw InvalidPart(ctx);
        }

        for (var i = 0; i < requested.Count; i++)
        {
            var (partNumber, etag) = requested[i];

            if (partNumber != i + 1 || !md5s.TryGetValue(partNumber, out var md5))
            {
                throw InvalidPart(ctx);
            }

            if (!string.Equals(etag.Trim('"'), md5, StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidPart(ctx);
            }
        }
    }

    private static S3Exception InvalidPart(S3Context ctx) => new(
        400,
        "InvalidPart",
        "One or more of the specified parts could not be found. The part may not have been uploaded, or " +
        "the specified entity tag may not have matched the part's entity tag.",
        ctx.Resource);

    /// <summary>Parses a <c>&lt;CompleteMultipartUpload&gt;</c> document with <see cref="XmlReader"/>, DTDs
    /// prohibited and capped at <see cref="MaxParts"/> entries, so a hostile body cannot become unbounded
    /// memory.</summary>
    private static async Task<List<(int PartNumber, string ETag)>> ReadCompleteRequestAsync(S3Context ctx)
    {
        var settings = new XmlReaderSettings
        {
            Async = true,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxCompleteDocumentChars,
            XmlResolver = null,
            CloseInput = false,
        };

        var parts = new List<(int PartNumber, string ETag)>();
        var partNumber = 0;
        string? etag = null;

        try
        {
            using var reader = XmlReader.Create(ctx.Body, settings);

            // `ReadElementContentAsStringAsync` consumes the element and leaves the reader on the node after
            // it, so those two arms must not advance again — the SDK writes `<ETag>` before `<PartNumber>`
            // inside a `<Part>`, and a stray `ReadAsync` would swallow whichever came second.
            while (!reader.EOF)
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "PartNumber")
                {
                    var raw = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                    partNumber = int.Parse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture);
                    continue;
                }

                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "ETag")
                {
                    etag = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                    continue;
                }

                if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "Part")
                {
                    parts.Add((partNumber, etag ?? ""));
                    partNumber = 0;
                    etag = null;

                    if (parts.Count > MaxParts)
                    {
                        throw MalformedXml(ctx, $"at most {MaxParts} parts may be listed.");
                    }
                }

                await reader.ReadAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is XmlException or FormatException or OverflowException)
        {
            // The parser's own message names byte offsets in the client's document; the S3 code is the
            // whole answer a client can act on.
            throw MalformedXml(ctx, "the document did not validate against our published schema.");
        }

        if (parts.Count == 0)
        {
            throw MalformedXml(ctx, "no parts were listed.");
        }

        return parts;
    }

    private static S3Exception MalformedXml(S3Context ctx, string detail) => new(
        400, "MalformedXML", $"The XML you provided was not well-formed: {detail}", ctx.Resource);

    /// <summary>S3's <c>EntityTooSmall</c>/<c>EntityTooLarge</c> come out of Core as a
    /// <see cref="ValidationException"/> whose message opens with the code — the part rules live in
    /// <c>UploadSessionService</c>, which knows nothing about S3's error vocabulary. Anything else is a
    /// plain argument error and is left to the mapper.</summary>
    private static S3Exception? SizeError(ValidationException ex, S3Context ctx)
    {
        foreach (var code in SizeCodes)
        {
            if (ex.Message.StartsWith(code, StringComparison.Ordinal))
            {
                return new S3Exception(400, code, ex.Message, ctx.Resource);
            }
        }

        return null;
    }

    private static int PartNumber(S3Context ctx)
    {
        var raw = ctx.Request.Query["partNumber"].ToString();

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var partNumber) ||
            partNumber < 1 || partNumber > MaxParts)
        {
            throw new S3Exception(
                400,
                "InvalidArgument",
                $"Part number must be an integer between 1 and {MaxParts}, inclusive.",
                ctx.Resource);
        }

        return partNumber;
    }

    /// <summary><c>x-amz-checksum-sha256</c> is base64 of the 32 digest bytes on the wire and lower-case hex
    /// everywhere inside psps.</summary>
    private static string? ChecksumSha256(S3Context ctx)
    {
        var value = ctx.Request.Headers["x-amz-checksum-sha256"].ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var digest = new byte[32];
        if (!Convert.TryFromBase64String(value, digest, out var written) || written != digest.Length)
        {
            throw new S3Exception(
                400, "InvalidRequest", "Value for x-amz-checksum-sha256 header is invalid.", ctx.Resource);
        }

        return Convert.ToHexStringLower(digest);
    }

    private static bool After(string key, string uploadId, string keyMarker, string uploadIdMarker)
    {
        if (keyMarker.Length == 0)
        {
            return true;
        }

        var byKey = string.CompareOrdinal(key, keyMarker);
        return byKey > 0 || (byKey == 0 && string.CompareOrdinal(uploadId, uploadIdMarker) > 0);
    }

    private static int IntQuery(S3Context ctx, string name, int fallback, int min, int max)
    {
        var raw = ctx.Request.Query[name].ToString();
        if (string.IsNullOrEmpty(raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min)
        {
            throw new S3Exception(400, "InvalidArgument", $"Argument {name} is invalid.", ctx.Resource);
        }

        return Math.Min(value, max);
    }

    /// <summary>Every create refuses outright when the bucket is not there, exactly as <c>PutObject</c>
    /// does: without it a multipart upload would create the volume on its way to creating the key's
    /// parents.</summary>
    private async Task RequireBucketAsync(S3Context ctx)
    {
        try
        {
            var bucket = await names.StatAsync(ctx.BucketPath(), ctx.Ct).ConfigureAwait(false);
            if (bucket.Node.Kind == NodeKind.Folder)
            {
                return;
            }
        }
        catch (NotFoundException)
        {
            // Falls through to the refusal below.
        }

        throw new S3Exception(404, "NoSuchBucket", "The specified bucket does not exist.", ctx.Resource);
    }

    private static VirtualPath KeyPath(S3Context ctx)
    {
        if (ctx.Key.Length == 0)
        {
            throw new S3Exception(400, "InvalidArgument", "A key is required.", ctx.Resource);
        }

        return VirtualPath.Parse($"/{ctx.Bucket}/{ctx.Key}");
    }

    private static string Location(S3Context ctx)
    {
        var key = string.Join('/', ctx.Key.Split('/').Select(Uri.EscapeDataString));
        return $"{ctx.Request.Scheme}://{ctx.Request.Host.Value ?? ""}/{ctx.Bucket}/{key}";
    }

    private static string Number(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Iso8601(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

using System.Xml;
using Psps.Core.Paths;
using Psps.Core.Services;

namespace Psps.Server.Api.S3.Handlers;

/// <summary>The operations psps does not really have but must still answer the way S3 does (FS §14.2).
/// Three kinds live here:
///
/// <list type="bullet">
/// <item>Versioning and ACLs — <em>tolerated no-ops</em>. There is one account and one version of every
/// object, so there is nothing for these to configure; answering them with a canned document is what lets
/// rclone, the AWS CLI and Cyberduck finish a session they would otherwise abandon.</item>
/// <item>Tags — really stored, as one reserved entry in the node's metadata (see <see cref="S3Tags"/>).</item>
/// <item>Every other subresource — the "never configured" 404 clients special-case, the empty document S3
/// returns, or <c>NotImplemented</c>. None of them may fall through to a real operation: a
/// <c>GET /bucket?policy</c> answered by the listing handler would hand a client a bucket listing and let it
/// read the listing as a policy.</item>
/// </list></summary>
public sealed class MiscHandlers(NamespaceService names)
{
    /// <summary>The single owner of everything psps stores. There are no other identities to grant anything
    /// to, so this is both the owner and the sole grantee of every ACL the server reports.</summary>
    private const string Owner = "psps";

    /// <summary>A tag document is ten short pairs at most, so anything past this is not a tag document.
    /// Bounds the parse before the tag count is even looked at.</summary>
    private const long MaxTaggingDocumentChars = 64 * 1024;

    /// <summary>The empty document, which is how S3 says "versioning was never configured here" — no
    /// <c>Status</c> element at all, never <c>Enabled</c> and never <c>Suspended</c>.
    ///
    /// <para>Ruling, reversing the earlier one: <c>Suspended</c> does not mean "there are no versions", it
    /// means versioning was switched on and then off again, so old versions may well exist. rclone reads it
    /// exactly that way — its <c>purge</c> then lists <c>?versions</c>, gets the <c>NotImplemented</c> psps
    /// owes it (there is no versioning to list), and abandons the purge after three attempts. A bucket that
    /// never had versioning is the truth here and it is what every client already knows how to
    /// read.</para></summary>
    public async Task GetBucketVersioningAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatAsync(ctx).ConfigureAwait(false);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("VersioningConfiguration", S3Xml.Ns);
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Accepted and discarded. Ruling: enabling versioning is <em>not</em> refused, because a tool
    /// that turns it on as a matter of course (Cyberduck offers it on bucket creation) would otherwise fail
    /// a bucket it is about to use perfectly well. The subsequent <c>GetBucketVersioning</c> still reports a
    /// bucket with no versioning, so a client that checks is never misled about what it got.</summary>
    public async Task PutBucketVersioningAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatAsync(ctx).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>The one grant there is: full control to the owner. The same document answers a bucket and an
    /// object, because the same single identity owns both.</summary>
    public async Task GetAclAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatAsync(ctx).ConfigureAwait(false);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("AccessControlPolicy", S3Xml.Ns);

                writer.WriteStartElement("Owner");
                S3Xml.Element(writer, "ID", Owner);
                S3Xml.Element(writer, "DisplayName", Owner);
                writer.WriteEndElement();

                writer.WriteStartElement("AccessControlList");
                writer.WriteStartElement("Grant");

                writer.WriteStartElement("Grantee");

                // The xsi:type attribute is not decoration: it is how a client tells a canonical-user
                // grantee from a group or an email one, and a Grantee without it is ambiguous.
                writer.WriteAttributeString("xmlns", "xsi", null, "http://www.w3.org/2001/XMLSchema-instance");
                writer.WriteAttributeString("type", "http://www.w3.org/2001/XMLSchema-instance", "CanonicalUser");
                S3Xml.Element(writer, "ID", Owner);
                S3Xml.Element(writer, "DisplayName", Owner);
                writer.WriteEndElement();

                S3Xml.Element(writer, "Permission", "FULL_CONTROL");

                writer.WriteEndElement();
                writer.WriteEndElement();

                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Accepted and discarded, for the same reason as versioning: psps has exactly one identity, so
    /// there is no ACL that could be granted and none that could be taken away. A tool that sets
    /// <c>private</c> on every upload — the AWS CLI's default behaviour with <c>--acl</c>, and what
    /// Cyberduck does on a folder — is asking for what it already has.</summary>
    public async Task PutAclAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await StatAsync(ctx).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>The node's tag set, empty when it has none — an empty <c>TagSet</c> rather than a 404, which
    /// is what <c>GetObjectTagging</c> answers on an untagged object.</summary>
    public async Task GetTaggingAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var info = await StatAsync(ctx).ConfigureAwait(false);
        var tags = S3Tags.Read(S3Metadata.Deserialize(info.Node.UserMetaJson));

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement("Tagging", S3Xml.Ns);
                writer.WriteStartElement("TagSet");

                foreach (var (key, value) in tags)
                {
                    writer.WriteStartElement("Tag");
                    S3Xml.Element(writer, "Key", key);
                    S3Xml.Element(writer, "Value", value);
                    writer.WriteEndElement();
                }

                writer.WriteEndElement();
                writer.WriteEndElement();
            },
            ct: ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Replaces the whole tag set, which is what <c>PutObjectTagging</c> means — but only the tag
    /// set: the node's own metadata is read first and written back with the tags folded in, so tagging an
    /// object never costs it an <c>x-amz-meta-*</c> it was carrying.</summary>
    public async Task PutTaggingAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var info = await StatAsync(ctx).ConfigureAwait(false);

        var tags = await ReadTagSetAsync(ctx).ConfigureAwait(false);
        S3Tags.Validate(tags, ctx.Resource);

        var meta = S3Tags.Apply(S3Metadata.Deserialize(info.Node.UserMetaJson), tags);

        // FS §14.3's 2 KiB is over everything the node holds, tags included, so a tag set that would push an
        // already well-stocked object over the line is refused rather than stored. InvalidTag rather than
        // MetadataTooLarge: this request is a tagging request, and the tags are what will not fit.
        S3Metadata.EnsureWithinCap(
            meta.UserMeta,
            "InvalidTag",
            "The tag set you specified does not fit within the object's metadata limit.",
            ctx.Resource);

        await names.UpdateMetaAsync(TargetPath(ctx), meta, ctx.Ct).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status200OK;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>Removes the tag set and nothing else. 204, as S3 answers.</summary>
    public async Task DeleteTaggingAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var info = await StatAsync(ctx).ConfigureAwait(false);

        var meta = S3Tags.Apply(S3Metadata.Deserialize(info.Node.UserMetaJson), tags: null);
        await names.UpdateMetaAsync(TargetPath(ctx), meta, ctx.Ct).ConfigureAwait(false);

        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
        ctx.Response.ContentLength = 0;
    }

    /// <summary>Reading a subresource psps does not implement. Three answers, from
    /// <see cref="S3Subresource.Read"/>: the "was never configured" 404 whose code the client special-cases
    /// and carries on from, the empty document S3 itself returns, or <c>NotImplemented</c>.
    ///
    /// <para>Ruling: none of these touches the index, not even to check the bucket is there. The answer
    /// "psps has no lifecycle configuration for this" is equally true of a bucket that does not exist, and a
    /// tool that probes half a dozen subresources on connect should not pay six index reads to be told
    /// nothing six times.</para></summary>
    public async Task ReadSubresourceAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var name = S3Subresource.Find(ctx.Request.Query);
        var answer = name is null ? null : S3Subresource.Read(name);

        if (answer is null)
        {
            throw NotImplemented(ctx, name);
        }

        if (answer.ErrorCode is not null)
        {
            throw new S3Exception(answer.Status, answer.ErrorCode, answer.Message ?? "", ctx.Resource);
        }

        await S3Xml.WriteAsync(
            ctx.Response,
            writer =>
            {
                writer.WriteStartElement(answer.Root!, S3Xml.Ns);

                foreach (var (name2, value) in answer.Elements)
                {
                    S3Xml.Element(writer, name2, value);
                }

                writer.WriteEndElement();
            },
            answer.Status,
            ctx.Ct).ConfigureAwait(false);
    }

    /// <summary>Writing one is always <c>NotImplemented</c>, including for the subresources whose <em>read</em>
    /// has a canned answer. Accepting a lifecycle rule or an encryption configuration with a 200 and then
    /// never applying it is a lie the client has no way to detect; a 501 is a refusal it can report.</summary>
    public Task WriteSubresourceAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        throw NotImplemented(ctx, S3Subresource.Find(ctx.Request.Query));
    }

    /// <summary><c>UploadPartCopy</c> — a <c>?partNumber</c> PUT carrying <c>x-amz-copy-source</c>. It is
    /// post-v1 (FS §14.2): the part pipeline forwards and hashes the bytes the client sends, strictly in
    /// order (DS §6.2), and there is nowhere in it for bytes that arrive from a provider instead.</summary>
    public Task UploadPartCopyAsync(S3Context ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        throw new S3Exception(
            501,
            "NotImplemented",
            "UploadPartCopy is not implemented; copy the object with CopyObject instead.",
            ctx.Resource);
    }

    private static S3Exception NotImplemented(S3Context ctx, string? subresource) =>
        new(
            501,
            "NotImplemented",
            subresource is null
                ? "A header or operation you provided implies functionality that is not implemented."
                : $"The '{subresource}' operation is not implemented.",
            ctx.Resource);

    /// <summary>Confirms the bucket or object this request addresses is really there, and hands back what it
    /// is: a <see cref="Psps.Core.Errors.NotFoundException"/> becomes <c>NoSuchBucket</c> or <c>NoSuchKey</c>
    /// in the mapper according to the resource. Reading tags off a key that is not there has to be a 404, not
    /// an empty tag set, or a client would take a typo for an untagged object.</summary>
    private async Task<NodeInfo> StatAsync(S3Context ctx) =>
        await names.StatAsync(TargetPath(ctx), ctx.Ct).ConfigureAwait(false);

    /// <summary>The bucket itself for a bucket-level request, the object for a key-level one — the same
    /// handler serves both, because a bucket is a folder node and carries metadata exactly as a file does.</summary>
    private static VirtualPath TargetPath(S3Context ctx) =>
        ctx.Key.Length == 0 ? ctx.BucketPath() : VirtualPath.Parse($"/{ctx.Bucket}/{ctx.Key}");

    /// <summary>The <c>&lt;Tagging&gt;</c> document, streamed. Bounded by
    /// <see cref="MaxTaggingDocumentChars"/> and with DTDs and external entities refused outright, exactly as
    /// the <c>DeleteObjects</c> reader is.</summary>
    private static async Task<IReadOnlyList<KeyValuePair<string, string>>> ReadTagSetAsync(S3Context ctx)
    {
        var settings = new XmlReaderSettings
        {
            Async = true,
            IgnoreWhitespace = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = MaxTaggingDocumentChars,
            XmlResolver = null,
            CloseInput = false,
        };

        var tags = new List<KeyValuePair<string, string>>();
        string? key = null;

        try
        {
            using var reader = XmlReader.Create(ctx.Body, settings);

            // The loop advances the reader itself rather than in its condition, because
            // ReadElementContentAsStringAsync has ALREADY moved past the element it consumed: reading again
            // at the top of the next turn would step over whatever follows, and what follows a <Key> is its
            // <Value>.
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    await reader.ReadAsync().ConfigureAwait(false);
                    continue;
                }

                switch (reader.LocalName)
                {
                    case "Key":
                        key = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        break;

                    case "Value":
                        var value = await reader.ReadElementContentAsStringAsync().ConfigureAwait(false);
                        if (key is not null)
                        {
                            tags.Add(new KeyValuePair<string, string>(key, value));
                            key = null;
                        }

                        break;

                    default:
                        await reader.ReadAsync().ConfigureAwait(false);
                        break;
                }
            }
        }
        catch (XmlException)
        {
            throw new S3Exception(
                400,
                "MalformedXML",
                "The XML you provided was not well-formed or did not validate against our published schema.",
                ctx.Resource);
        }

        return tags;
    }
}

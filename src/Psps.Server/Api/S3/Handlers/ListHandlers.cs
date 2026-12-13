using System.Globalization;
using System.Text;
using System.Xml;
using Psps.Core.Services;
using Psps.Core.Services.S3Listing;

namespace Psps.Server.Api.S3.Handlers;

/// <summary>`ListObjectsV2` and legacy `ListObjects` (FS §14.1, §14.2). Both are the same listing —
/// <see cref="S3KeyLister"/> does the prefix/delimiter folding against the index — with a different set of
/// paging parameters bolted on: v2 speaks `continuation-token`/`start-after` and reports `KeyCount`, v1
/// speaks `marker`/`NextMarker` and does not.
///
/// <para>The bucket is stat'd first. The lister answers an unknown bucket with an empty listing, exactly as
/// it answers an empty one, so without this the 404 <c>NoSuchBucket</c> a client needs would come back as
/// <c>200 &lt;ListBucketResult/&gt;</c>.</para></summary>
public sealed class ListHandlers(NamespaceService names, S3KeyLister lister)
{
    /// <summary>S3's own cap; a larger `max-keys` is clamped rather than refused, and the clamped value is
    /// what the response echoes (DS §10.2).</summary>
    private const int MaxKeysCap = 1000;

    /// <summary>A folder marker is a zero-byte object, so its ETag is the MD5 of nothing at all — the same
    /// answer S3 gives for a directory marker created by a console or by rclone.</summary>
    private const string EmptyObjectETag = "\"d41d8cd98f00b204e9800998ecf8427e\"";

    public Task ListObjectsV2Async(S3Context ctx) => ListAsync(ctx, v2: true);

    public Task ListObjectsAsync(S3Context ctx) => ListAsync(ctx, v2: false);

    private async Task ListAsync(S3Context ctx, bool v2)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        await names.StatAsync(ctx.BucketPath(), ctx.Ct).ConfigureAwait(false);

        var query = ctx.Request.Query;
        var prefix = Text(query, "prefix") ?? "";
        var delimiter = Text(query, "delimiter");
        var urlEncoded = string.Equals(Text(query, "encoding-type"), "url", StringComparison.OrdinalIgnoreCase);
        var maxKeys = MaxKeys(ctx, query);

        var continuationToken = v2 ? Text(query, "continuation-token") : null;
        var startAfter = v2 ? Text(query, "start-after") : null;
        var marker = v2 ? null : Text(query, "marker");

        // A continuation token wins over start-after, as it does in S3: the token already encodes where the
        // previous page stopped.
        var startAfterKey = continuationToken is not null ? DecodeToken(ctx, continuationToken) : startAfter ?? marker;

        // Explicit folder nodes are listed as zero-byte keys ending in '/' only for list-type=2 without a
        // delimiter (FS §14.1) — with a delimiter they are common prefixes instead, and v1 has no such
        // convention at all.
        var includeFolderMarkers = v2 && delimiter is null;

        var result = await lister
            .ListAsync(new S3ListRequest(ctx.Bucket!, prefix, delimiter, startAfterKey, maxKeys, includeFolderMarkers), ctx.Ct)
            .ConfigureAwait(false);

        await S3Xml.WriteAsync(
            ctx.Response,
            writer => Write(writer, ctx, result, v2, prefix, delimiter, maxKeys, urlEncoded, continuationToken, startAfter, marker),
            ct: ctx.Ct).ConfigureAwait(false);
    }

    private static void Write(
        XmlWriter writer,
        S3Context ctx,
        S3ListResult result,
        bool v2,
        string prefix,
        string? delimiter,
        int maxKeys,
        bool urlEncoded,
        string? continuationToken,
        string? startAfter,
        string? marker)
    {
        writer.WriteStartElement("ListBucketResult", S3Xml.Ns);

        S3Xml.Element(writer, "Name", ctx.Bucket);
        S3Xml.Element(writer, "Prefix", Encode(prefix, urlEncoded));
        S3Xml.Element(writer, "MaxKeys", maxKeys.ToString(CultureInfo.InvariantCulture));
        S3Xml.Element(writer, "Delimiter", Encode(delimiter, urlEncoded));
        S3Xml.Element(writer, "IsTruncated", result.IsTruncated ? "true" : "false");
        S3Xml.Element(writer, "EncodingType", urlEncoded ? "url" : null);

        if (v2)
        {
            S3Xml.Element(
                writer,
                "KeyCount",
                (result.Objects.Count + result.CommonPrefixes.Count).ToString(CultureInfo.InvariantCulture));
            S3Xml.Element(writer, "ContinuationToken", continuationToken);
            S3Xml.Element(writer, "StartAfter", Encode(startAfter, urlEncoded));
            S3Xml.Element(
                writer,
                "NextContinuationToken",
                result.IsTruncated && result.NextStartAfterKey is not null ? EncodeToken(result.NextStartAfterKey) : null);
        }
        else
        {
            // v1 always carries <Marker>, empty when the client sent none.
            S3Xml.Element(writer, "Marker", Encode(marker ?? "", urlEncoded));
            S3Xml.Element(
                writer,
                "NextMarker",
                result.IsTruncated ? Encode(result.NextStartAfterKey, urlEncoded) : null);
        }

        foreach (var entry in result.Objects)
        {
            writer.WriteStartElement("Contents");
            S3Xml.Element(writer, "Key", Encode(entry.Key, urlEncoded));
            S3Xml.Element(writer, "LastModified", Iso8601(entry.Node.Mtime));
            S3Xml.Element(writer, "ETag", entry.Blob?.ETag ?? EmptyObjectETag);
            S3Xml.Element(
                writer,
                "Size",
                (entry.Blob?.Size ?? entry.Node.Size).ToString(CultureInfo.InvariantCulture));
            S3Xml.Element(writer, "StorageClass", "STANDARD");
            writer.WriteEndElement();
        }

        foreach (var commonPrefix in result.CommonPrefixes)
        {
            writer.WriteStartElement("CommonPrefixes");
            S3Xml.Element(writer, "Prefix", Encode(commonPrefix, urlEncoded));
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
    }

    /// <summary>`max-keys` absent is <see cref="MaxKeysCap"/>; anything larger is clamped to it; 0 is a legal
    /// request for nothing at all (and is never truncated); a negative or unparseable value is
    /// <c>InvalidArgument</c>, which is what S3 answers.</summary>
    private static int MaxKeys(S3Context ctx, IQueryCollection query)
    {
        var raw = Text(query, "max-keys");
        if (raw is null)
        {
            return MaxKeysCap;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
        {
            throw new S3Exception(
                400, "InvalidArgument", "Argument max-keys must be an integer between 0 and 2147483647.", ctx.Resource);
        }

        return Math.Min(value, MaxKeysCap);
    }

    /// <summary>The continuation token is base64url of the key the previous page stopped after — the same
    /// encoding the REST cursors use. It is opaque to the client, so a token that is not ours is
    /// <c>InvalidArgument</c> rather than an empty listing that would silently lose objects.</summary>
    private static string EncodeToken(string key) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(key)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string DecodeToken(S3Context ctx, string token)
    {
        var base64 = token.Replace('-', '+').Replace('_', '/');
        base64 += (base64.Length % 4) switch { 2 => "==", 3 => "=", _ => "" };

        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        }
        catch (FormatException)
        {
            throw new S3Exception(
                400, "InvalidArgument", "The continuation token provided is incorrect.", ctx.Resource);
        }
    }

    /// <summary>`encoding-type=url` percent-encodes every value that can hold a character XML cannot carry —
    /// keys, prefixes, delimiters and markers — so a client can ask for a listing of keys containing control
    /// characters and still parse the answer.</summary>
    private static string? Encode(string? value, bool urlEncoded) =>
        value is null || !urlEncoded ? value : Uri.EscapeDataString(value);

    private static string? Text(IQueryCollection query, string name)
    {
        var value = query[name].ToString();
        return value.Length == 0 ? null : value;
    }

    /// <summary>The timestamp format every S3 XML document uses: UTC, milliseconds, <c>Z</c>.</summary>
    private static string Iso8601(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

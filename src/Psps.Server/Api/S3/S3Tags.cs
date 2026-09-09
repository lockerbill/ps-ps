using System.Text;
using Psps.Core.Services;

namespace Psps.Server.Api.S3;

/// <summary>Object and bucket tags (FS §14.2). psps has no tag store of its own and is not going to grow
/// one: a tag set is a handful of short strings that belongs to exactly one node, which is what the node's
/// user-metadata document already is. So the whole set is stored there as a single reserved entry,
/// <see cref="MetaKey"/>, holding the query-string form S3 itself uses in <c>x-amz-tagging</c> —
/// <c>k=v&amp;k2=v2</c>, percent-encoded.
///
/// <para>The key is reserved (<c>psps-</c>, see <see cref="S3Metadata.SystemKeyPrefix"/>), so it is never
/// written back out as an <c>x-amz-meta-*</c> header. That is not tidiness: a client that read
/// <c>x-amz-meta-psps-tags</c> off a <c>HEAD</c> and sent it back on the next <c>PUT</c> — which is exactly
/// what a copy tool does — would turn its own tags into ordinary user metadata, and the next
/// <c>GetObjectTagging</c> would disagree with the one before it.</para></summary>
public static class S3Tags
{
    /// <summary>The reserved user-metadata key the encoded set lives under.</summary>
    public const string MetaKey = "psps-tags";

    /// <summary>The header <c>PutObject</c> and <c>CreateMultipartUpload</c> carry a tag set in.</summary>
    public const string Header = "x-amz-tagging";

    /// <summary>S3's own limits, enforced here so a set that would be refused by S3 is refused by psps
    /// rather than stored and silently returned as something no other implementation would accept.</summary>
    private const int MaxTags = 10;

    private const int MaxKeyChars = 128;
    private const int MaxValueChars = 256;

    /// <summary>The tag set stored on a node, in the order it was written; empty when the node carries
    /// none. A stored value that will not parse is read as no tags at all rather than as an error: it can
    /// only have got there by something other than this server writing the column.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Read(IReadOnlyDictionary<string, string>? userMeta) =>
        userMeta is not null && userMeta.TryGetValue(MetaKey, out var encoded) ? Decode(encoded) : [];

    /// <summary>Parses the <c>k=v&amp;k2=v2</c> form. Both halves are percent-decoded, and a <c>+</c> is
    /// read as a space: the encoder below never emits a bare one (a literal plus comes out as <c>%2B</c>),
    /// so accepting the form-encoded spelling costs nothing and is what an SDK writing the
    /// <c>x-amz-tagging</c> header may send.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> Decode(string? encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded))
        {
            return [];
        }

        var tags = new List<KeyValuePair<string, string>>();

        foreach (var pair in encoded.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=', StringComparison.Ordinal);
            var key = Unescape(equals < 0 ? pair : pair[..equals]);
            var value = equals < 0 ? "" : Unescape(pair[(equals + 1)..]);

            if (key.Length > 0)
            {
                tags.Add(new KeyValuePair<string, string>(key, value));
            }
        }

        return tags;
    }

    /// <summary>The stored form of <paramref name="tags"/>. Percent-encoding, not form encoding, so a
    /// value's own <c>&amp;</c>, <c>=</c> or <c>+</c> survives a round trip.</summary>
    public static string Encode(IEnumerable<KeyValuePair<string, string>> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var text = new StringBuilder();

        foreach (var (key, value) in tags)
        {
            if (text.Length > 0)
            {
                text.Append('&');
            }

            text.Append(Uri.EscapeDataString(key)).Append('=').Append(Uri.EscapeDataString(value));
        }

        return text.ToString();
    }

    /// <summary>S3's limits on a set: at most ten tags, a key of at most 128 characters and a value of at
    /// most 256, no duplicate keys. <c>InvalidTag</c> is the code S3 answers each of these with.</summary>
    public static void Validate(IReadOnlyList<KeyValuePair<string, string>> tags, string? resource)
    {
        ArgumentNullException.ThrowIfNull(tags);

        if (tags.Count > MaxTags)
        {
            throw new S3Exception(
                400, "InvalidTag", $"An object may carry at most {MaxTags} tags.", resource);
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var (key, value) in tags)
        {
            if (key.Length > MaxKeyChars || value.Length > MaxValueChars)
            {
                throw new S3Exception(
                    400,
                    "InvalidTag",
                    $"A tag key may be at most {MaxKeyChars} characters and a tag value at most {MaxValueChars}.",
                    resource);
            }

            if (!seen.Add(key))
            {
                throw new S3Exception(400, "InvalidTag", "A tag key may appear only once in a tag set.", resource);
            }
        }
    }

    /// <summary>The node's metadata with <paramref name="tags"/> put in place of whatever tag set it had —
    /// or with the set removed when <paramref name="tags"/> is null. Everything else the node carries is
    /// kept: setting tags must not be a way to lose an object's <c>x-amz-meta-*</c>.</summary>
    public static NodeMeta Apply(
        IReadOnlyDictionary<string, string>? userMeta,
        IReadOnlyList<KeyValuePair<string, string>>? tags)
    {
        var merged = userMeta is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(userMeta, StringComparer.Ordinal);

        if (tags is null || tags.Count == 0)
        {
            merged.Remove(MetaKey);
        }
        else
        {
            merged[MetaKey] = Encode(tags);
        }

        // Null content type and mtime leave the node's own alone (NamespaceService.UpdateMetaAsync).
        return new NodeMeta(null, null, merged);
    }

    /// <summary><paramref name="meta"/> with the tag set an <c>x-amz-tagging</c> header asked for folded
    /// into it, or unchanged when the request carried no such header. This is the whole of tagging on the
    /// upload path: a <c>PutObject</c> that names tags stores them exactly where
    /// <c>PutObjectTagging</c> would have.</summary>
    public static NodeMeta WithRequestTags(NodeMeta meta, HttpRequest request, string? resource)
    {
        ArgumentNullException.ThrowIfNull(meta);
        ArgumentNullException.ThrowIfNull(request);

        var header = request.Headers[Header].ToString();
        if (string.IsNullOrWhiteSpace(header))
        {
            return meta;
        }

        var tags = Decode(header);
        Validate(tags, resource);

        var merged = Apply(meta.UserMeta, tags).UserMeta;

        // The 2 KiB of FS §14.3 is over what the node ENDS UP holding, so it is re-checked once the encoded
        // tag set has been folded in: the per-header check in S3Metadata.ReadUserMeta ran before this entry
        // existed, and ten maximal tags are ~3.8 KiB on their own.
        S3Metadata.EnsureWithinCap(
            merged,
            "MetadataTooLarge",
            "Your metadata headers exceed the maximum allowed metadata size.",
            resource);

        return meta with { UserMeta = merged };
    }

    private static string Unescape(string value) => Uri.UnescapeDataString(value.Replace('+', ' '));
}

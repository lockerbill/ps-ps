using System.Security.Cryptography;
using System.Text;

namespace Psps.Server.Api.S3.Auth;

/// <summary>The pure pieces of AWS Signature Version 4 canonicalisation (DS §9.3): URI and query encoding,
/// canonical headers, and the HMAC signing-key chain. No request or credential state lives here, so every
/// rule is testable against the published AWS vectors.</summary>
public static class SigV4Canonical
{
    private const string HexUpper = "0123456789ABCDEF";

    /// <summary>URI-encodes one <em>decoded</em> path segment S3-style: the unreserved set
    /// <c>A-Za-z0-9-_.~</c> is kept and every other byte becomes <c>%XX</c> with uppercase hex. '/' is a
    /// separator, so a '/' inside a single segment is encoded.
    ///
    /// This builds a canonical path; it is not what verification uses. A request's canonical URI is its raw
    /// path taken verbatim (see <see cref="SigV4RequestView"/>).</summary>
    public static string EncodePathSegment(string segment) => Encode(segment);

    /// <summary>RFC 3986 encoding for a query key or value: '=' and '&amp;' are encoded, space becomes
    /// <c>%20</c>, and '+' is a literal plus so it becomes <c>%2B</c>.</summary>
    public static string EncodeQueryValue(string value) => Encode(value);

    /// <summary>Builds a canonical URI from a <em>decoded</em> path by encoding each segment once. This is
    /// the signing-side helper — used by tests and tools, and as the caller's fallback when the host cannot
    /// hand over the raw request target. Verification does not go through here: the canonical URI of an
    /// incoming request is its raw path verbatim (see <see cref="SigV4RequestView"/>), because re-encoding a
    /// path the client already encoded is exactly the double-encoding DS §9.3 forbids.</summary>
    public static string CanonicalUri(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return "/";
        }

        var builder = new StringBuilder(path.Length + 8);
        if (path[0] != '/')
        {
            builder.Append('/');
        }

        var first = true;
        foreach (var range in path.AsSpan().Split('/'))
        {
            if (!first)
            {
                builder.Append('/');
            }

            first = false;
            AppendEncoded(builder, path.AsSpan()[range]);
        }

        return builder.ToString();
    }

    /// <summary>Canonical query string: every key and value encoded once, then sorted by encoded key and,
    /// for repeated keys, by encoded value. A key with no value renders as <c>key=</c>.
    /// <paramref name="excludeKey"/> drops <c>X-Amz-Signature</c> from a presigned request.</summary>
    public static string CanonicalQuery(
        IEnumerable<KeyValuePair<string, string?>> query,
        string? excludeKey = null)
    {
        ArgumentNullException.ThrowIfNull(query);

        var pairs = new List<(string Key, string Value)>();
        foreach (var (key, value) in query)
        {
            if (excludeKey is not null && string.Equals(key, excludeKey, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            pairs.Add((EncodeQueryValue(key), EncodeQueryValue(value ?? string.Empty)));
        }

        pairs.Sort(static (a, b) =>
        {
            var byKey = string.CompareOrdinal(a.Key, b.Key);
            return byKey != 0 ? byKey : string.CompareOrdinal(a.Value, b.Value);
        });

        var builder = new StringBuilder();
        foreach (var (key, value) in pairs)
        {
            if (builder.Length > 0)
            {
                builder.Append('&');
            }

            builder.Append(key).Append('=').Append(value);
        }

        return builder.ToString();
    }

    /// <summary>Canonical headers block: one <c>name:value\n</c> line per signed header, names lowercased and
    /// sorted, values trimmed with runs of inner whitespace collapsed to a single space. A signed header that
    /// the request does not carry contributes an empty value, which makes the signature fail to match — the
    /// same answer S3 gives.</summary>
    public static string CanonicalHeaders(IReadOnlyList<string> signedHeaders, Func<string, string?> headerLookup)
    {
        ArgumentNullException.ThrowIfNull(signedHeaders);
        ArgumentNullException.ThrowIfNull(headerLookup);

        var names = new List<string>(signedHeaders.Count);
        foreach (var name in signedHeaders)
        {
            names.Add(name.ToLowerInvariant());
        }

        names.Sort(StringComparer.Ordinal);

        var builder = new StringBuilder();
        foreach (var name in names)
        {
            builder.Append(name).Append(':').Append(NormaliseHeaderValue(headerLookup(name))).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>The SigV4 signing key: HMAC chain kSecret → kDate → kRegion → kService → kSigning.</summary>
    public static byte[] SigningKey(string secret, string date, string region, string service)
    {
        ArgumentNullException.ThrowIfNull(secret);

        var kSecret = Encoding.UTF8.GetBytes("AWS4" + secret);
        var kDate = HMACSHA256.HashData(kSecret, Encoding.UTF8.GetBytes(date));
        var kRegion = HMACSHA256.HashData(kDate, Encoding.UTF8.GetBytes(region));
        var kService = HMACSHA256.HashData(kRegion, Encoding.UTF8.GetBytes(service));
        return HMACSHA256.HashData(kService, "aws4_request"u8);
    }

    /// <summary>Lowercase hex, the only form SigV4 signatures are written in.</summary>
    public static string Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(bytes);

    public static string Sha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(data, digest);
        return Hex(digest);
    }

    /// <summary>Trims and collapses a header value the way SigV4 requires before it is signed.</summary>
    internal static string NormaliseHeaderValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(value.Length);
        var pendingSpace = false;
        foreach (var ch in value)
        {
            if (ch is ' ' or '\t')
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        return builder.ToString();
    }

    private static string Encode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var builder = new StringBuilder(value.Length);
        AppendEncoded(builder, value.AsSpan());
        return builder.ToString();
    }

    private static void AppendEncoded(StringBuilder builder, ReadOnlySpan<char> value)
    {
        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        byte[]? rented = null;
        var bytes = maxBytes <= 256
            ? stackalloc byte[256]
            : (rented = System.Buffers.ArrayPool<byte>.Shared.Rent(maxBytes)).AsSpan();

        try
        {
            var written = Encoding.UTF8.GetBytes(value, bytes);
            foreach (var b in bytes[..written])
            {
                if (IsUnreserved(b))
                {
                    builder.Append((char)b);
                }
                else
                {
                    builder.Append('%').Append(HexUpper[b >> 4]).Append(HexUpper[b & 0x0F]);
                }
            }
        }
        finally
        {
            if (rented is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static bool IsUnreserved(byte b) =>
        b is >= (byte)'A' and <= (byte)'Z' ||
        b is >= (byte)'a' and <= (byte)'z' ||
        b is >= (byte)'0' and <= (byte)'9' ||
        b is (byte)'-' or (byte)'_' or (byte)'.' or (byte)'~';
}

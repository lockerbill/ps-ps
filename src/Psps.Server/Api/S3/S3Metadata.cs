using System.Globalization;
using System.Text;
using System.Text.Json;
using Psps.Core.Services;

namespace Psps.Server.Api.S3;

/// <summary>The <c>x-amz-meta-*</c> half of an object (FS §14.3), in both directions: off a
/// <c>PutObject</c>/<c>CopyObject</c> request into the <see cref="NodeMeta"/> the node stores, and back out
/// of that node onto a <c>GET</c>/<c>HEAD</c> response.
///
/// <para>Header names are case-insensitive on the wire and are stored lower-cased, so the set a client reads
/// back is the set it wrote whichever casing it used. The cap is 2 KiB over the whole set — keys and values
/// together, as S3 counts it — and exceeding it is <c>MetadataTooLarge</c>, refused before a single byte of
/// the body is read.</para></summary>
public static class S3Metadata
{
    /// <summary>What S3 stores when a client sends no <c>Content-Type</c> (DS §10.2). Deliberately not
    /// <c>application/octet-stream</c>, which is what the REST surface defaults to: an S3 client comparing
    /// what it uploaded with what it reads back would see a difference.</summary>
    public const string DefaultContentType = "binary/octet-stream";

    /// <summary>Metadata keys reserved for psps itself — the placement hint below, and Task 8's object
    /// tags. Stored on the node like any other entry, never echoed as an <c>x-amz-meta-*</c> header.</summary>
    public const string SystemKeyPrefix = "psps-";

    /// <summary>FS §14.3: <c>x-amz-meta-psps-partition</c> on <c>PutObject</c>/<c>CreateMultipartUpload</c>
    /// overrides placement.</summary>
    public const string PartitionKey = "psps-partition";

    /// <summary>rclone's modification time, "seconds[.fraction]" since the epoch. It becomes the node's
    /// <c>mtime</c> AND stays in the set, because rclone compares what it reads back with what it wrote.</summary>
    public const string MtimeKey = "mtime";

    public const int MaxTotalBytes = 2048;

    /// <summary>The epoch second below which a bare number is not believed to be one (1973-03-03). Without a
    /// floor, <c>x-amz-meta-mtime: 2023</c> — a year, written by a tool that thinks the field is a date —
    /// would be read as 33 minutes past the epoch and stamped on the object as its modification time, which
    /// is both wrong and silent. The cost is that a genuine timestamp inside the first three years of the
    /// epoch is refused; nothing psps can store was modified in 1970.</summary>
    public const long MinPlausibleEpochSeconds = 100_000_000;

    private const string HeaderPrefix = "x-amz-meta-";

    /// <summary>Everything about the object that is not its bytes, read off the request: the
    /// <c>Content-Type</c> (defaulted), the mtime the metadata asked for, and the metadata set itself (null
    /// when the client sent none, which means "store nothing" rather than "clear what is there").</summary>
    public static NodeMeta Read(HttpRequest request, string? resource)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userMeta = ReadUserMeta(request.Headers, resource);
        var mtime = userMeta is not null && userMeta.TryGetValue(MtimeKey, out var raw) ? ParseMtime(raw) : null;
        var contentType = string.IsNullOrWhiteSpace(request.ContentType) ? DefaultContentType : request.ContentType;

        return new NodeMeta(contentType, mtime, userMeta);
    }

    /// <summary>The <c>x-amz-meta-*</c> headers as a lower-cased map, or null when there are none.</summary>
    public static IReadOnlyDictionary<string, string>? ReadUserMeta(IHeaderDictionary headers, string? resource)
    {
        ArgumentNullException.ThrowIfNull(headers);

        Dictionary<string, string>? meta = null;
        var bytes = 0;

        foreach (var (name, value) in headers)
        {
            if (!name.StartsWith(HeaderPrefix, StringComparison.OrdinalIgnoreCase) || name.Length == HeaderPrefix.Length)
            {
                continue;
            }

            var key = name[HeaderPrefix.Length..].ToLowerInvariant();

            // Repeated headers arrive joined with commas, which is how S3 (and HTTP) treat them.
            var text = value.ToString();

            meta ??= new Dictionary<string, string>(StringComparer.Ordinal);
            meta[key] = text;

            bytes += Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(text);
            if (bytes > MaxTotalBytes)
            {
                throw new S3Exception(
                    400,
                    "MetadataTooLarge",
                    "Your metadata headers exceed the maximum allowed metadata size.",
                    resource);
            }
        }

        return meta;
    }

    /// <summary>The size FS §14.3 caps: every key and every value in the set, as UTF-8, added up. It counts
    /// the reserved entries too — <c>psps-tags</c> in particular — because they are stored on the node like
    /// any other entry and a client that could not see them counted would be able to keep ~6 KiB against a
    /// published 2 KiB.</summary>
    public static int TotalBytes(IReadOnlyDictionary<string, string>? meta)
    {
        if (meta is null)
        {
            return 0;
        }

        var bytes = 0;
        foreach (var (key, value) in meta)
        {
            bytes += Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
        }

        return bytes;
    }

    /// <summary>Refuses a metadata set over <see cref="MaxTotalBytes"/>. The code differs by caller because
    /// S3's does: too much metadata on a write is <c>MetadataTooLarge</c>, while a tag set that will not fit
    /// is the tag request's problem and is <c>InvalidTag</c>.</summary>
    public static void EnsureWithinCap(IReadOnlyDictionary<string, string>? meta, string code, string message, string? resource)
    {
        if (TotalBytes(meta) > MaxTotalBytes)
        {
            throw new S3Exception(400, code, message, resource);
        }
    }

    /// <summary>rclone's <c>mtime</c>: unix seconds with an optional fraction, with RFC 3339 accepted as
    /// well because other tools write that. Anything unreadable — or a bare number too small to be a
    /// believable epoch second (<see cref="MinPlausibleEpochSeconds"/>) — is null: the object still arrives
    /// and the value is still stored and echoed back, it just does not move the node's clock.</summary>
    public static DateTimeOffset? ParseMtime(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        if (decimal.TryParse(
                value,
                NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture,
                out var seconds))
        {
            // A number is unambiguously the epoch form, so it is never re-tried as a date: "2023" is either
            // an implausible epoch second or a year, and guessing which would be worse than refusing it.
            if (seconds < MinPlausibleEpochSeconds)
            {
                return null;
            }

            // The ceiling is checked before the multiply, not after: decimal holds numbers far larger than
            // a tick count, so scaling one of those up by 10^7 throws OverflowException rather than
            // producing a value to compare, and a header is not worth a 500.
            if (seconds > long.MaxValue / TimeSpan.TicksPerSecond)
            {
                return null;
            }

            // Decimal rather than double: a fractional unix second in double loses the sub-millisecond
            // digits rclone can write, and the value has to round-trip.
            var ticks = seconds * TimeSpan.TicksPerSecond;

            try
            {
                return DateTimeOffset.UnixEpoch.AddTicks((long)ticks);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        return DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : null;
    }

    /// <summary>The partition a <c>x-amz-meta-psps-partition</c> asked for (FS §14.3), or null.</summary>
    public static string? PartitionOverride(IReadOnlyDictionary<string, string>? userMeta) =>
        userMeta is not null && userMeta.TryGetValue(PartitionKey, out var name) && !string.IsNullOrWhiteSpace(name)
            ? name
            : null;

    /// <summary>The node's stored metadata document, or null when it has none or the column does not hold a
    /// string map (which nothing this server writes can produce, but the column is free text in SQLite).</summary>
    public static IReadOnlyDictionary<string, string>? Deserialize(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes one <c>x-amz-meta-&lt;key&gt;</c> header per entry, system keys excepted.</summary>
    public static void Write(HttpResponse response, string? userMetaJson)
    {
        ArgumentNullException.ThrowIfNull(response);

        var meta = Deserialize(userMetaJson);
        if (meta is null)
        {
            return;
        }

        foreach (var (key, value) in meta)
        {
            if (key.StartsWith(SystemKeyPrefix, StringComparison.Ordinal))
            {
                continue;
            }

            response.Headers[HeaderPrefix + key] = value;
        }
    }
}

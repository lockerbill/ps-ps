using System.Collections.Immutable;
using System.Text;
using Psps.Core.Errors;

namespace Psps.Core.Paths;

/// <summary>An absolute, NFC-normalised virtual path (FS §3.1, DS §3.1). Always constructed through
/// <see cref="Parse"/>/<see cref="TryParse"/> or <see cref="Append"/>, which apply <see cref="PathRules"/>.</summary>
public readonly record struct VirtualPath
{
    private readonly ImmutableArray<string> _segments;

    private VirtualPath(string value, ImmutableArray<string> segments)
    {
        Value = value;
        _segments = segments;
    }

    public static VirtualPath Root { get; } = new("/", ImmutableArray<string>.Empty);

    /// <summary>"/" for root, otherwise "/a/b" — NFC-normalised, no trailing slash.</summary>
    public string Value { get; }

    public bool IsRoot => _segments.IsDefaultOrEmpty;

    public bool IsVolume => _segments.Length == 1;

    /// <summary>Last path segment, or "" for root.</summary>
    public string Name => _segments.IsDefaultOrEmpty ? "" : _segments[^1];

    /// <summary>First path segment, or null for root.</summary>
    public string? Volume => _segments.IsDefaultOrEmpty ? null : _segments[0];

    public ImmutableArray<string> Segments => _segments.IsDefault ? ImmutableArray<string>.Empty : _segments;

    /// <summary>Root is 0, a volume is 1, etc.</summary>
    public int Depth => _segments.IsDefaultOrEmpty ? 0 : _segments.Length;

    public VirtualPath Parent
    {
        get
        {
            if (IsRoot)
            {
                return Root;
            }

            return _segments.Length == 1 ? Root : FromSegments(_segments.RemoveAt(_segments.Length - 1));
        }
    }

    public static VirtualPath Parse(string path)
    {
        if (!TryParse(path, out var result, out var error))
        {
            throw new InvalidPathException(error!, $"Invalid path (reason: {error}).");
        }

        return result;
    }

    /// <summary>
    /// Parse rules, in order (DS §3.1): not null/empty; must start with '/'; NFC-normalise; split on '/';
    /// drop a single trailing empty segment (trailing slash) unless root; every segment via
    /// <see cref="PathRules.ValidateName"/>; first segment additionally via <see cref="PathRules.ValidateVolumeName"/>;
    /// total UTF-8 byte length &lt;= <see cref="PathRules.MaxPathBytes"/>.
    /// </summary>
    public static bool TryParse(string path, out VirtualPath result, out string? error)
    {
        if (string.IsNullOrEmpty(path))
        {
            result = default;
            error = "Empty";
            return false;
        }

        if (path[0] != '/')
        {
            result = default;
            error = "NotAbsolute";
            return false;
        }

        var normalized = path.Normalize(NormalizationForm.FormC);

        if (normalized == "/")
        {
            result = Root;
            error = null;
            return true;
        }

        var raw = normalized.Split('/');
        var segments = raw[1..]; // drop the empty segment produced by the leading '/'

        if (segments.Length > 0 && segments[^1].Length == 0)
        {
            segments = segments[..^1];
        }

        for (var i = 0; i < segments.Length; i++)
        {
            var reason = i == 0 ? PathRules.ValidateVolumeName(segments[i]) : PathRules.ValidateName(segments[i]);
            if (reason is not null)
            {
                result = default;
                error = reason;
                return false;
            }
        }

        var value = "/" + string.Join('/', segments);
        if (Encoding.UTF8.GetByteCount(value) > PathRules.MaxPathBytes)
        {
            result = default;
            error = "TooLong";
            return false;
        }

        result = FromSegments(ImmutableArray.Create(segments));
        error = null;
        return true;
    }

    /// <summary>Appends and validates a single name (as a volume name when appending to root).</summary>
    public VirtualPath Append(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var normalizedName = name.Normalize(NormalizationForm.FormC);
        var reason = IsRoot ? PathRules.ValidateVolumeName(normalizedName) : PathRules.ValidateName(normalizedName);
        if (reason is not null)
        {
            throw new InvalidPathException(reason, $"Invalid name '{normalizedName}' (reason: {reason}).");
        }

        var newSegments = _segments.IsDefaultOrEmpty
            ? ImmutableArray.Create(normalizedName)
            : _segments.Add(normalizedName);

        var value = "/" + string.Join('/', newSegments);
        if (Encoding.UTF8.GetByteCount(value) > PathRules.MaxPathBytes)
        {
            throw new InvalidPathException("TooLong", $"Path exceeds {PathRules.MaxPathBytes} bytes.");
        }

        return new VirtualPath(value, newSegments);
    }

    /// <summary>Strict ancestor check: true only when <paramref name="other"/> is properly nested under this path.</summary>
    public bool IsAncestorOf(VirtualPath other)
    {
        if (Segments.Length >= other.Segments.Length)
        {
            return false;
        }

        for (var i = 0; i < Segments.Length; i++)
        {
            if (!string.Equals(Segments[i], other.Segments[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public ProviderPath ToProviderPath() =>
        IsRoot ? ProviderPath.Root : new ProviderPath(string.Join('/', Segments));

    public bool Equals(VirtualPath other) => string.Equals(Value, other.Value, StringComparison.Ordinal);

    public override int GetHashCode() => Value is null ? 0 : string.GetHashCode(Value, StringComparison.Ordinal);

    public override string ToString() => Value;

    private static VirtualPath FromSegments(ImmutableArray<string> segments) =>
        segments.IsDefaultOrEmpty ? Root : new VirtualPath("/" + string.Join('/', segments), segments);
}

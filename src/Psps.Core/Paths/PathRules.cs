using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Psps.Core.Paths;

/// <summary>Name and volume-name validation shared by <see cref="VirtualPath"/> (FS §3.1, ADR-0010).</summary>
public static partial class PathRules
{
    public const int MaxPathBytes = 1024;
    public const int MaxNameBytes = 255;

    public static readonly ImmutableHashSet<string> ReservedVolumeNames =
        ImmutableHashSet.Create(StringComparer.Ordinal, "v1", "s", "healthz", "readyz", "metrics", "openapi");

    [GeneratedRegex("^[a-z0-9](?:[a-z0-9.-]{1,61}[a-z0-9])$", RegexOptions.CultureInvariant)]
    private static partial Regex BucketNameRegex();

    /// <summary>Returns null if <paramref name="name"/> is a valid path segment, else a reason:
    /// Empty, Dot, Slash, Control, Whitespace, TooLong, Reserved (starts with ".psps").</summary>
    public static string? ValidateName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (name.Length == 0)
        {
            return "Empty";
        }

        if (name is "." or "..")
        {
            return "Dot";
        }

        if (name.Contains('/', StringComparison.Ordinal))
        {
            return "Slash";
        }

        foreach (var ch in name)
        {
            // Reject NUL through US (control range) plus DEL/C1 controls.
            if (char.IsControl(ch))
            {
                return "Control";
            }
        }

        if (char.IsWhiteSpace(name[0]) || char.IsWhiteSpace(name[^1]))
        {
            return "Whitespace";
        }

        if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes)
        {
            return "TooLong";
        }

        if (name.StartsWith(".psps", StringComparison.Ordinal))
        {
            return "Reserved";
        }

        return null;
    }

    /// <summary>Volume (top-level folder) names go through <see cref="ValidateName"/> plus the reserved-route
    /// list and the S3 bucket-name rule (ADR-0010): reason "Reserved" or "InvalidVolumeName".</summary>
    public static string? ValidateVolumeName(string name)
    {
        var reason = ValidateName(name);
        if (reason is not null)
        {
            return reason;
        }

        if (ReservedVolumeNames.Contains(name))
        {
            return "Reserved";
        }

        if (!IsBucketName(name))
        {
            return "InvalidVolumeName";
        }

        return null;
    }

    /// <summary>S3 bucket-name rule: 3-63 chars, lowercase alphanumeric/dot/hyphen, starts/ends alphanumeric,
    /// no "..", not an IPv4 dotted quad. Does not check the reserved-route list.</summary>
    public static bool IsBucketName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        if (!BucketNameRegex().IsMatch(name))
        {
            return false;
        }

        if (name.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        return !IsIPv4DottedQuad(name);
    }

    private static bool IsIPv4DottedQuad(string name)
    {
        var parts = name.Split('.');
        if (parts.Length != 4)
        {
            return false;
        }

        foreach (var part in parts)
        {
            if (part.Length is 0 or > 3)
            {
                return false;
            }

            foreach (var ch in part)
            {
                if (ch is < '0' or > '9')
                {
                    return false;
                }
            }

            if (!int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value > 255)
            {
                return false;
            }
        }

        return true;
    }
}

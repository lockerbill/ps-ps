using Psps.Core.Abstractions.Storage;

namespace Psps.Adapters.LocalFs;

/// <summary>Keeps every OS path this adapter touches inside the partition root, and rejects names the host
/// filesystem cannot store (Windows). See <c>docs/providers/localfs.md</c>.
///
/// <para><see cref="Path.Combine(string, string)"/> alone is not containment: on Windows a segment like
/// <c>C:evil.txt</c> is drive-rooted, so Combine DISCARDS everything before it and the result lands outside
/// the root. Every mapped path is therefore re-checked with <see cref="Path.GetFullPath(string)"/> against the
/// root's own full path.</para></summary>
internal static class PathContainment
{
    private const string Provider = "localfs";

    /// <summary>Reserved DOS device names: unusable as a file name on Windows with or without an extension
    /// (<c>NUL</c>, <c>nul.txt</c>, …).</summary>
    private static readonly HashSet<string> WindowsReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static readonly char[] WindowsInvalidChars = ['<', '>', ':', '"', '|', '?', '*', '\\'];

    /// <summary>The prefix every contained path must start with: the root's full path plus a trailing
    /// directory separator (the root itself compares equal to it minus that separator).</summary>
    public static string RootPrefix(string root)
    {
        var full = Path.GetFullPath(root);
        return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
    }

    /// <summary>Throws unless <paramref name="osPath"/> resolves to <paramref name="rootPrefix"/>'s directory
    /// or something inside it. Ordinal comparison: the check is about the literal path the OS will open, not
    /// about culture-aware equality.</summary>
    public static void RequireInsideRoot(string osPath, string rootPrefix)
    {
        var full = Path.GetFullPath(osPath);
        var isRootItself = full.Length == rootPrefix.Length - 1 &&
            string.CompareOrdinal(full, 0, rootPrefix, 0, full.Length) == 0;

        if (isRootItself || full.StartsWith(rootPrefix, StringComparison.Ordinal))
        {
            return;
        }

        throw new StorageException(Provider, "path escapes the partition root");
    }

    /// <summary>Rejects, on Windows only, the names NTFS/Win32 cannot store: reserved device names, names
    /// ending in a dot or space (silently trimmed by the OS, so two distinct virtual names would collide on
    /// one file), and the characters Win32 forbids. The virtual namespace rules (<c>PathRules</c>) are
    /// unchanged — this is a LocalFs-on-Windows limitation, reported as a provider error.</summary>
    public static void RequireStorableSegment(string segment)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var dot = segment.IndexOf('.', StringComparison.Ordinal);
        var stem = dot >= 0 ? segment[..dot] : segment;

        if (WindowsReservedNames.Contains(stem) ||
            segment.EndsWith('.') ||
            segment.EndsWith(' ') ||
            segment.IndexOfAny(WindowsInvalidChars) >= 0)
        {
            throw new StorageException(Provider, $"name not storable on this filesystem: '{segment}'");
        }
    }
}

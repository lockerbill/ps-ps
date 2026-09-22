using System.Text;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Adapters.Dropbox;

/// <summary>How a <see cref="ProviderPath"/> is spelled to Dropbox, and back (DS §7.5).
///
/// <para>Dropbox names the account root <c>""</c> — not <c>"/"</c> — and every other path
/// <c>/</c>-rooted: <c>/ps-ps/a/b.txt</c>. The partition's root folder is the first segment (or segments) of
/// everything it owns (ADR-0002).</para>
///
/// <para><b>Names ending in a space or a period are refused.</b> Dropbox itself refuses them (they would not
/// survive a sync to a Windows client), so the adapter refuses them first — with a message naming the RULE,
/// never the name — rather than spending a request to learn the same thing. A stat of such a path therefore
/// throws instead of answering null, which placement treats as this partition being unable to take the
/// upload.</para>
///
/// <para><b>Only the last component of <c>path_display</c> is promised the stored casing</b> (Dropbox's own
/// documentation), so <see cref="FromApiPath"/> strips the partition root by SEGMENT COUNT rather than by
/// string comparison: the root may come back spelled differently from how the partition names it.</para></summary>
internal static class DropboxPaths
{
    /// <summary>The Dropbox spelling of an account-relative path: <c>""</c> for the account root,
    /// <c>/a/b</c> otherwise.</summary>
    public static string ToApiPath(ProviderPath full)
    {
        if (full.IsRoot)
        {
            return "";
        }

        foreach (var segment in full.Value.Split('/'))
        {
            if (segment.EndsWith(' ') || segment.EndsWith('.'))
            {
                throw new StorageException(
                    DropboxErrors.Provider,
                    "Dropbox refuses a file or folder name that ends with a space or a period.");
            }
        }

        return "/" + full.Value;
    }

    /// <summary>The Dropbox spelling of a partition path: the partition <paramref name="root"/> first, then
    /// <paramref name="path"/> under it.</summary>
    public static string ToApiPath(string root, ProviderPath path)
    {
        ArgumentNullException.ThrowIfNull(root);

        var full = root.Length == 0 ? path : new ProviderPath(root).Combine(path);
        return ToApiPath(full);
    }

    /// <summary>A <c>path_display</c> (or <c>path_lower</c>) read back as a path relative to the partition
    /// root, NFC-normalised (ADR-0015). Throws a <see cref="StorageException"/> for a path that is not under
    /// the root at all — the provider answering about something this partition does not own.</summary>
    public static ProviderPath FromApiPath(string root, string apiPath)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(apiPath);

        var rootSegments = root.Length == 0 ? [] : root.Split('/');
        var segments = apiPath.Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length < rootSegments.Length)
        {
            throw OutsideRoot();
        }

        for (var i = 0; i < rootSegments.Length; i++)
        {
            if (!string.Equals(Nfc(segments[i]), Nfc(rootSegments[i]), StringComparison.OrdinalIgnoreCase))
            {
                throw OutsideRoot();
            }
        }

        // A dot segment could walk a path out of the root it appears to be under; Dropbox never reports one,
        // so any that arrives is somebody else's doing.
        if (segments.Any(segment => segment is "." or ".."))
        {
            throw OutsideRoot();
        }

        var relative = segments[rootSegments.Length..];
        return relative.Length == 0
            ? ProviderPath.Root
            : new ProviderPath(string.Join('/', relative.Select(Nfc)));
    }

    /// <summary>ADR-0015: a provider-reported name becomes a <see cref="ProviderPath"/> only in NFC. macOS
    /// clients hand Dropbox decomposed names, and Core compares provider paths ordinally — two spellings of
    /// the same name would otherwise read as two different objects, and the case-only-sibling guard would
    /// see a difference that is not there. A name that cannot be normalised (an unpaired surrogate) is kept
    /// as the provider spelled it; refusing to list it would be worse.</summary>
    public static string Nfc(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        try
        {
            return name.IsNormalized(NormalizationForm.FormC) ? name : name.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            return name;
        }
    }

    private static StorageException OutsideRoot() =>
        new(DropboxErrors.Provider, "the provider reported a path outside the partition root.");
}

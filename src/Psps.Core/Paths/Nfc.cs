using System.Text;

namespace Psps.Core.Paths;

/// <summary>The one NFC helper (ADR-0015). <see cref="VirtualPath.Parse"/> and <see cref="ProviderPath.Parse"/>
/// put a path in Normalization Form C; the <see cref="ProviderPath"/> record constructor does NOT, so a path
/// built with <c>new ProviderPath(…)</c> carries whatever form it was given. Anything compared with a path
/// segment (a provider-reported name, an index row, a segment of a constructed path) is therefore put through
/// here first, so two spellings of one name (macOS clients hand providers decomposed names) are never
/// mistaken for two names or for a case difference. The adapters and Core's case guard all go through here,
/// so the rule cannot drift between them.</summary>
public static class Nfc
{
    /// <summary><paramref name="name"/> in NFC. A name that cannot be normalised (an unpaired surrogate) is
    /// returned exactly as given, a name the parsers would refuse: it can only come from a provider listing or
    /// a constructed path, and refusing to read it back would be worse than comparing it as spelled.</summary>
    public static string Of(string name)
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
}

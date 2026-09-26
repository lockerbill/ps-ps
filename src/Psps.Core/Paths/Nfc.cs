using System.Text;

namespace Psps.Core.Paths;

/// <summary>The one NFC helper (ADR-0015). A name becomes a <see cref="VirtualPath"/> or a
/// <see cref="ProviderPath"/> segment only in Normalization Form C, and anything compared with such a segment —
/// a provider-reported name, an index row — is put in the same form first, so two spellings of one name
/// (macOS clients hand providers decomposed names) are never mistaken for two names or for a case
/// difference. The adapters and Core's case guard all go through here, so the rule cannot drift between
/// them.</summary>
public static class Nfc
{
    /// <summary><paramref name="name"/> in NFC. A name that cannot be normalised (an unpaired surrogate) is
    /// returned exactly as given: refusing to read it back would be worse than comparing it as spelled.</summary>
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

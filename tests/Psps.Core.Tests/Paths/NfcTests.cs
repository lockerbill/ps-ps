using System.Text;
using FluentAssertions;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Paths;

/// <summary>The one NFC helper every adapter and Core's case guard share (ADR-0015, ADR-0025). The names are
/// written with escapes: an editor or a checkout that normalises the source file would otherwise turn the
/// decomposed literal into the composed one, and the facts would compare a string with itself.</summary>
public sealed class NfcTests
{
    private const string Decomposed = "Cafe\u0301.txt";

    private const string Composed = "Caf\u00e9.txt";

    [Fact]
    public void A_decomposed_name_comes_back_composed()
    {
        Decomposed.IsNormalized(NormalizationForm.FormC).Should().BeFalse("the fact only means something if the input is not NFC");

        Nfc.Of(Decomposed).Should().Be(Composed);
    }

    [Fact]
    public void A_name_already_in_NFC_is_returned_as_the_same_instance()
    {
        var name = "report.txt";

        Nfc.Of(name).Should().BeSameAs(name);
    }

    [Fact]
    public void A_name_that_cannot_be_normalised_is_returned_as_spelled()
    {
        var unpaired = "bad\ud800name";

        Nfc.Of(unpaired).Should().Be(unpaired);
    }

    /// <summary>NFC is applied by the parsers, not by the type: <see cref="ProviderPath.Parse"/> and
    /// <see cref="VirtualPath.Parse"/> normalise, while the <see cref="ProviderPath"/> record constructor takes
    /// its value as given. Anything compared with a constructed path has to go through <see cref="Nfc.Of"/>.</summary>
    [Fact]
    public void Parse_normalises_but_the_record_constructor_does_not()
    {
        ProviderPath.Parse("docs/" + Decomposed).Value.Should().Be("docs/" + Composed);
        VirtualPath.Parse("/docs/" + Decomposed).Value.Should().Be("/docs/" + Composed);

        new ProviderPath("docs/" + Decomposed).Value.Should().Be("docs/" + Decomposed);
    }
}

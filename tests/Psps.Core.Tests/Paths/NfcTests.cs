using FluentAssertions;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Paths;

/// <summary>The one NFC helper every adapter and Core's case guard share (ADR-0015, ADR-0025).</summary>
public sealed class NfcTests
{
    [Fact]
    public void A_decomposed_name_comes_back_composed()
    {
        Nfc.Of("Café.txt").Should().Be("Café.txt");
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
}

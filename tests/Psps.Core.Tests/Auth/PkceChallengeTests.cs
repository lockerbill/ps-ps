using System.Text.RegularExpressions;
using FluentAssertions;
using Psps.Core.Auth;

namespace Psps.Core.Tests.Auth;

/// <summary>PKCE (RFC 7636) verifier/challenge generation for the two public OAuth clients (ADR-0022): a
/// hard-coded vector pins the encoding, and separate facts pin the verifier's shape.</summary>
public sealed class PkceChallengeTests
{
    [Fact]
    public void Create_returns_a_43_character_verifier_drawn_from_the_unreserved_set()
    {
        var (verifier, _) = PkceChallenge.Create();

        verifier.Should().HaveLength(43);
        Regex.IsMatch(verifier, "^[A-Za-z0-9_-]+$").Should().BeTrue("base64url is a subset of RFC 3986's unreserved characters");
    }

    [Fact]
    public void Create_returns_a_different_verifier_each_call()
    {
        var (first, _) = PkceChallenge.Create();
        var (second, _) = PkceChallenge.Create();

        first.Should().NotBe(second);
    }

    /// <summary>RFC 7636 Appendix B's worked example, verbatim.</summary>
    [Fact]
    public void Challenge_matches_the_rfc7636_appendix_b_vector()
    {
        const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
        const string ExpectedChallenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

        PkceChallenge.Challenge(Verifier).Should().Be(ExpectedChallenge);
    }

    [Fact]
    public void Create_pairs_the_verifier_with_its_own_challenge()
    {
        var (verifier, challenge) = PkceChallenge.Create();

        challenge.Should().Be(PkceChallenge.Challenge(verifier));
        challenge.Should().NotContain("=", "S256 challenges are unpadded base64url");
    }
}

using FluentAssertions;
using Psps.Server.Security;

namespace Psps.Server.Tests.Security;

/// <summary>The real hasher, not a fake: these are the DS §8.5 parameters and the PHC string an
/// already-stored password has to keep verifying against.</summary>
public sealed class Argon2PasswordHasherTests
{
    private const string Password = "correct horse";

    private readonly Argon2PasswordHasher _hasher = new();

    [Fact]
    public void Hash_writes_a_PHC_string_carrying_the_documented_parameters()
    {
        var hash = _hasher.Hash(Password);

        hash.Should().StartWith("$argon2id$v=19$m=65536,t=3,p=1$");
    }

    [Fact]
    public void Hash_salts_every_password_freshly_and_both_hashes_verify()
    {
        var first = _hasher.Hash(Password);
        var second = _hasher.Hash(Password);

        first.Should().NotBe(second);
        _hasher.Verify(Password, first).Should().BeTrue();
        _hasher.Verify(Password, second).Should().BeTrue();
    }

    [Fact]
    public void Verify_rejects_the_wrong_password()
    {
        var hash = _hasher.Hash(Password);

        _hasher.Verify("wrong", hash).Should().BeFalse();
    }

    [Fact]
    public void Verify_answers_false_for_a_hash_it_cannot_read()
    {
        var hash = _hasher.Hash(Password);
        var truncated = hash[..^4];
        var wrongVariant = "$argon2i$" + hash["$argon2id$".Length..];

        _hasher.Verify(Password, "").Should().BeFalse();
        _hasher.Verify(Password, "not-a-phc-string").Should().BeFalse();
        _hasher.Verify(Password, truncated).Should().BeFalse();
        _hasher.Verify(Password, wrongVariant).Should().BeFalse();
    }

    /// <summary>The parse guards themselves (DS §8.5), each one shown on a hash that is otherwise REAL:
    /// the test takes a string <c>Hash</c> just produced, replaces exactly one <c>$</c>-delimited field, and
    /// asserts <c>Verify</c> now answers false. Mutating a live hash rather than asserting against a
    /// hand-written literal is what makes each row provably about the guard it names — a typo in a literal
    /// would fail for the wrong reason and look identical. None of these reaches a derivation at all;
    /// <c>TryParse</c> refuses first, so a corrupted or hand-edited row can neither throw nor ask this
    /// process for a gigabyte of work. (The truncated case above is the contrast: it parses and loses the
    /// final comparison, which is why it covers none of this.)</summary>
    [Theory]
    // The variant and the version.
    [InlineData(1, "argon2i", "another Argon2 variant")]
    [InlineData(2, "v=16", "a version this implementation does not read")]
    [InlineData(2, "", "no version field at all")]
    // The cost fields, out of range at both ends.
    [InlineData(3, "m=4,t=3,p=1", "m below the floor of 8")]
    [InlineData(3, "m=2097152,t=3,p=1", "m above the 1 GiB ceiling")]
    [InlineData(3, "m=-65536,t=3,p=1", "a negative m")]
    [InlineData(3, "m=65536,t=0,p=1", "t below 1")]
    [InlineData(3, "m=65536,t=17,p=1", "t above 16")]
    [InlineData(3, "m=65536,t=3,p=0", "p below 1")]
    [InlineData(3, "m=65536,t=3,p=17", "p above 16")]
    // m < 8 * p: the Argon2 rule the per-field bounds alone do not enforce.
    [InlineData(3, "m=64,t=3,p=9", "m below 8 * p")]
    // The cost fields, malformed rather than out of range.
    [InlineData(3, "m=65536,t=x,p=1", "a non-numeric t")]
    [InlineData(3, "memory=65536,t=3,p=1", "a misnamed m field")]
    [InlineData(3, "m=65536,t=3", "only two cost fields")]
    // The base64 fields: undecodable, or decoding to something too short to be a salt or a tag.
    [InlineData(4, "!!!not-base64!!!", "a salt that does not decode")]
    [InlineData(4, "YWJj", "a salt under 8 bytes")]
    [InlineData(5, "!!!not-base64!!!", "a hash that does not decode")]
    [InlineData(5, "YQ", "a hash under 4 bytes")]
    public void Verify_answers_false_when_one_field_of_a_real_hash_is_made_unreadable(int field, string replacement, string why)
    {
        // "$argon2id$v=19$m=…,t=…,p=…$<salt>$<hash>" splits into ["", "argon2id", "v=19", costs, salt, hash].
        var parts = _hasher.Hash(Password).Split('$');
        parts[field] = replacement;

        _hasher.Verify(Password, string.Join('$', parts)).Should().BeFalse(why);
    }

    /// <summary>The control for the theory above: the same round trip with NO field replaced verifies, so
    /// every row there is failing on the one field it changed and not on how the string was taken apart and
    /// put back together.</summary>
    [Fact]
    public void Splitting_a_real_hash_on_dollar_and_rejoining_it_changes_nothing()
    {
        var hash = _hasher.Hash(Password);

        var rejoined = string.Join('$', hash.Split('$'));

        rejoined.Should().Be(hash);
        _hasher.Verify(Password, rejoined).Should().BeTrue();
    }

    /// <summary>The two shapes a single-field replacement cannot make: a field count other than six.</summary>
    [Fact]
    public void Verify_answers_false_for_a_hash_with_the_wrong_number_of_fields()
    {
        var parts = _hasher.Hash(Password).Split('$');

        // Five fields (the tag dropped) and seven (an empty one appended).
        _hasher.Verify(Password, string.Join('$', parts[..5])).Should().BeFalse("too few fields");
        _hasher.Verify(Password, string.Join('$', parts) + "$").Should().BeFalse("too many fields");

        // Six fields, but the first is not empty: the leading "$" is missing its place.
        parts[0] = "x";
        _hasher.Verify(Password, string.Join('$', parts)).Should().BeFalse("something before the leading '$'");
    }

    [Fact]
    public void Hash_and_Verify_handle_a_1_KiB_password()
    {
        var password = new string('p', 1024);

        var hash = _hasher.Hash(password);

        _hasher.Verify(password, hash).Should().BeTrue();
        _hasher.Verify(password[..1023], hash).Should().BeFalse();
    }
}

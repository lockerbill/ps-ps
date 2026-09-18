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

    [Fact]
    public void Hash_and_Verify_handle_a_1_KiB_password()
    {
        var password = new string('p', 1024);

        var hash = _hasher.Hash(password);

        _hasher.Verify(password, hash).Should().BeTrue();
        _hasher.Verify(password[..1023], hash).Should().BeFalse();
    }
}

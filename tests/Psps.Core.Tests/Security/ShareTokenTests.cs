using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Psps.Core.Security;

namespace Psps.Core.Tests.Security;

public sealed class ShareTokenTests
{
    [Fact]
    public void Create_returns_a_43_character_base64url_token()
    {
        var (token, _) = ShareToken.Create();

        token.Should().HaveLength(43);
        token.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        token.Should().NotContain("=");
    }

    [Fact]
    public void Create_produces_a_different_token_every_time()
    {
        var (first, _) = ShareToken.Create();
        var (second, _) = ShareToken.Create();

        first.Should().NotBe(second);
    }

    [Fact]
    public void Create_hash_is_the_SHA256_of_the_token()
    {
        var (token, hash) = ShareToken.Create();

        hash.Should().Be(ShareToken.HashOf(token));
        hash.Should().Be(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))));
        hash.Should().HaveLength(64);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789012345678901234567890123456789ab")]      // 42
    [InlineData("0123456789012345678901234567890123456789abcd")]    // 44
    [InlineData("0123456789012345678901234567890123456789ab+")]     // base64, not base64url
    [InlineData("0123456789012345678901234567890123456789ab/")]
    [InlineData("0123456789012345678901234567890123456789ab=")]
    public void LooksValid_rejects_anything_that_is_not_the_token_shape(string candidate) =>
        ShareToken.LooksValid(candidate).Should().BeFalse();

    [Fact]
    public void LooksValid_accepts_a_created_token()
    {
        var (token, _) = ShareToken.Create();

        ShareToken.LooksValid(token).Should().BeTrue();
    }
}

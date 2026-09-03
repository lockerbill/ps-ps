using FluentAssertions;
using Psps.Core.Security;

namespace Psps.Core.Tests.Security;

public sealed class ApiKeyFormatTests
{
    [Fact]
    public void Create_returns_token_matching_the_documented_shape()
    {
        var (token, prefix, hash) = ApiKeyFormat.Create();

        token.Should().MatchRegex("^psps_[A-Za-z0-9]{8}_[A-Za-z0-9_-]{43}$");
        token.Should().StartWith($"psps_{prefix}_");
        prefix.Should().HaveLength(8);
        hash.Should().HaveLength(64);
        hash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public void Create_hash_matches_HashOf_of_the_token()
    {
        var (token, _, hash) = ApiKeyFormat.Create();

        ApiKeyFormat.HashOf(token).Should().Be(hash);
    }

    [Fact]
    public void Create_produces_unique_tokens()
    {
        var (tokenA, _, _) = ApiKeyFormat.Create();
        var (tokenB, _, _) = ApiKeyFormat.Create();

        tokenA.Should().NotBe(tokenB);
    }

    [Fact]
    public void TryParse_extracts_the_prefix_from_a_well_formed_token()
    {
        var (token, prefix, _) = ApiKeyFormat.Create();

        ApiKeyFormat.TryParse(token, out var parsedPrefix).Should().BeTrue();
        parsedPrefix.Should().Be(prefix);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("psps_short_x")]
    [InlineData("wrongprefix_abcdefgh_012345678901234567890123456789012")]
    public void TryParse_rejects_malformed_tokens(string token)
    {
        ApiKeyFormat.TryParse(token, out _).Should().BeFalse();
    }

    [Fact]
    public void HashOf_is_deterministic()
    {
        var (token, _, _) = ApiKeyFormat.Create();

        ApiKeyFormat.HashOf(token).Should().Be(ApiKeyFormat.HashOf(token));
    }
}

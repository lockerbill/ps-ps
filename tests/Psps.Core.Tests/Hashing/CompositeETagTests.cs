using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

public sealed class CompositeETagTests
{
    [Fact]
    public void Compute_matches_the_known_two_part_vector()
    {
        var part1 = new byte[5 * 1024 * 1024];
        var part2 = new byte[3 * 1024 * 1024];
        new Random(1).NextBytes(part1);
        new Random(2).NextBytes(part2);

        var part1Md5 = MD5.HashData(part1);
        var part2Md5 = MD5.HashData(part2);

        var concatenated = new byte[part1Md5.Length + part2Md5.Length];
        part1Md5.CopyTo(concatenated, 0);
        part2Md5.CopyTo(concatenated, part1Md5.Length);
        var expected = $"{Convert.ToHexStringLower(MD5.HashData(concatenated))}-2";

        CompositeETag.Compute([part1Md5, part2Md5]).Should().Be(expected);
    }

    [Fact]
    public void Single_part_still_uses_the_composite_form_with_count_1()
    {
        var partMd5 = MD5.HashData("only part"u8.ToArray());
        var expected = $"{Convert.ToHexStringLower(MD5.HashData(partMd5))}-1";

        CompositeETag.Compute([partMd5]).Should().Be(expected);
    }

    [Fact]
    public void Zero_parts_throws()
    {
        var act = () => CompositeETag.Compute([]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Null_parts_throws()
    {
        var act = () => CompositeETag.Compute(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Quote_wraps_the_etag_in_double_quotes()
    {
        CompositeETag.Quote("abc123-2").Should().Be("\"abc123-2\"");
    }
}

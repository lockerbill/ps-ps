using System.Text;
using FluentAssertions;
using Psps.Server.Api.S3.Auth;

namespace Psps.Server.Tests.S3.Auth;

/// <summary>The check values published with the CRC-32 (poly 0xEDB88320 reflected) and CRC-32C
/// (0x82F63B78) definitions: the digest of the ASCII string "123456789".</summary>
public sealed class S3ChecksumsTests
{
    private static readonly byte[] CheckInput = Encoding.ASCII.GetBytes("123456789");

    [Fact]
    public void Crc32_matches_the_published_check_value()
    {
        S3Checksums.Crc32(CheckInput).Should().Be(0xCBF43926);
    }

    [Fact]
    public void Crc32C_matches_the_published_check_value()
    {
        S3Checksums.Crc32C(CheckInput).Should().Be(0xE3069283);
    }

    [Fact]
    public void Crc32_of_nothing_is_zero()
    {
        S3Checksums.Crc32(ReadOnlySpan<byte>.Empty).Should().Be(0u);
        S3Checksums.Crc32C(ReadOnlySpan<byte>.Empty).Should().Be(0u);
    }

    [Theory]
    [InlineData("x-amz-checksum-crc32")]
    [InlineData("x-amz-checksum-crc32c")]
    [InlineData("x-amz-checksum-sha1")]
    [InlineData("x-amz-checksum-sha256")]
    public void CreateHasher_understands_the_four_s3_checksum_trailers(string header)
    {
        using var hasher = S3Checksums.CreateHasher(header);

        hasher.Should().NotBeNull();
    }

    [Fact]
    public void CreateHasher_returns_null_for_a_header_that_is_not_a_checksum()
    {
        S3Checksums.CreateHasher("x-amz-trailer-signature").Should().BeNull();
    }

    [Fact]
    public void An_incremental_hasher_gives_the_same_answer_as_one_shot()
    {
        using var incremental = S3Checksums.CreateHasher("x-amz-checksum-crc32")!;
        incremental.Append(CheckInput.AsSpan(0, 4));
        incremental.Append(CheckInput.AsSpan(4));

        // The digest travels as its four big-endian bytes, base64 encoded.
        var expected = Convert.ToBase64String([0xCB, 0xF4, 0x39, 0x26]);

        incremental.ToBase64().Should().Be(expected);
    }
}

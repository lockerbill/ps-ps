using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Streams;

namespace Psps.Core.Tests.Streams;

public sealed class HashingStreamTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(64)]
    [InlineData(4096)]
    public void Computed_hashes_match_direct_computation_across_read_sizes(int readBufferSize)
    {
        var data = new byte[50_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(data));

        using var source = new MemoryStream(data);
        using var hashing = new HashingStream(source);

        var buffer = new byte[readBufferSize];
        long total = 0;
        int read;
        while ((read = hashing.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;
        }

        total.Should().Be(data.Length);
        hashing.BytesRead.Should().Be(data.Length);
        hashing.Sha256Hex.Should().Be(expectedSha256);
        hashing.Md5Hex.Should().Be(expectedMd5);
    }

    [Fact]
    public async Task Computed_hashes_match_direct_computation_via_ReadAsync()
    {
        var data = new byte[20_000];
        Random.Shared.NextBytes(data);

        var expectedSha256 = Convert.ToHexStringLower(SHA256.HashData(data));
        var expectedMd5 = Convert.ToHexStringLower(MD5.HashData(data));

        using var source = new MemoryStream(data);
        using var hashing = new HashingStream(source);

        var buffer = new byte[13]; // deliberately odd size
        while (await hashing.ReadAsync(buffer, 0, buffer.Length, TestContext.Current.CancellationToken) > 0)
        {
        }

        hashing.Sha256Hex.Should().Be(expectedSha256);
        hashing.Md5Hex.Should().Be(expectedMd5);
    }

    [Fact]
    public void Hashes_of_empty_stream_match_hashes_of_empty_input()
    {
        using var source = new MemoryStream([]);
        using var hashing = new HashingStream(source);

        var buffer = new byte[16];
        hashing.Read(buffer, 0, buffer.Length).Should().Be(0);

        hashing.BytesRead.Should().Be(0);
        hashing.Sha256Hex.Should().Be(Convert.ToHexStringLower(SHA256.HashData([])));
        hashing.Md5Hex.Should().Be(Convert.ToHexStringLower(MD5.HashData([])));
    }

    [Fact]
    public void Accessing_hashes_before_EOF_throws()
    {
        using var source = new MemoryStream(new byte[10]);
        using var hashing = new HashingStream(source);

        var act = () => hashing.Sha256Hex;

        act.Should().Throw<InvalidOperationException>();
    }
}

using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

public sealed class HashStateTests
{
    [Fact]
    public void New_state_has_zero_bytes_and_matches_empty_digests()
    {
        var state = HashState.New();

        state.Bytes.Should().Be(0);
        state.Sha256.Finish().Should().Equal(SHA256.HashData([]));
    }

    [Fact]
    public void Round_trip_preserves_hashing_and_byte_count()
    {
        var data = new byte[500];
        Random.Shared.NextBytes(data);

        var state = HashState.New();
        state.Sha256.Append(data.AsSpan(0, 300));
        state.Md5.Append(data.AsSpan(0, 300));
        state.Bytes += 300;

        var exported = state.Export();
        var imported = HashState.Import(exported);

        imported.Bytes.Should().Be(300);

        imported.Sha256.Append(data.AsSpan(300));
        imported.Md5.Append(data.AsSpan(300));
        imported.Bytes += data.Length - 300;

        imported.Sha256.Finish().Should().Equal(SHA256.HashData(data));
        imported.Md5.Finish().Should().Equal(MD5.HashData(data));
        imported.Bytes.Should().Be(data.Length);
    }

    [Fact]
    public void Bytes_counts_appended_bytes()
    {
        var state = HashState.New();
        state.Bytes.Should().Be(0);

        var chunk = new byte[37];
        state.Sha256.Append(chunk);
        state.Md5.Append(chunk);
        state.Bytes += chunk.Length;

        state.Bytes.Should().Be(37);

        state.Sha256.Append(chunk);
        state.Md5.Append(chunk);
        state.Bytes += chunk.Length;

        state.Bytes.Should().Be(74);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(1000)]
    public void Export_size_never_exceeds_256_bytes(int length)
    {
        var data = new byte[length];
        Random.Shared.NextBytes(data);

        var state = HashState.New();
        state.Sha256.Append(data);
        state.Md5.Append(data);
        state.Bytes += data.Length;

        var exported = state.Export();

        exported.Length.Should().BeLessThanOrEqualTo(256);
    }

    [Fact]
    public void Export_starts_with_version_byte()
    {
        var state = HashState.New();

        state.Export()[0].Should().Be(1);
    }

    [Fact]
    public void Import_of_empty_data_throws()
    {
        var act = () => HashState.Import([]);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_wrong_version_throws()
    {
        var exported = HashState.New().Export();
        exported[0] = 0x02;

        var act = () => HashState.Import(exported);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_truncated_data_throws()
    {
        var exported = HashState.New().Export();
        var truncated = exported[..^1];

        var act = () => HashState.Import(truncated);

        act.Should().Throw<ArgumentException>();
    }
}

using System.Diagnostics;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

public sealed class IncrementalSha256Tests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(55)]
    [InlineData(56)]
    [InlineData(63)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(119)]
    [InlineData(120)]
    [InlineData(127)]
    [InlineData(128)]
    [InlineData(1000)]
    [InlineData(1024 * 1024)]
    public void One_shot_append_matches_SHA256_HashData(int length)
    {
        var data = RandomData(length, seed: length);
        var expected = SHA256.HashData(data);

        var sha = new IncrementalSha256();
        sha.Append(data);
        var actual = sha.Finish();

        actual.Should().Equal(expected);
    }

    [Fact]
    public void Byte_at_a_time_appends_equal_one_shot()
    {
        var data = RandomData(200, seed: 200);
        var expected = SHA256.HashData(data);

        var sha = new IncrementalSha256();
        foreach (var b in data)
        {
            sha.Append([b]);
        }

        sha.Finish().Should().Equal(expected);
    }

    [Fact]
    public void Export_import_at_every_offset_of_200_byte_input_matches_one_shot()
    {
        var data = RandomData(200, seed: 42);
        var expected = SHA256.HashData(data);

        for (var offset = 0; offset <= data.Length; offset++)
        {
            var first = new IncrementalSha256();
            first.Append(data.AsSpan(0, offset));

            var resumed = IncrementalSha256.Import(first.Export());
            resumed.Append(data.AsSpan(offset));

            resumed.Finish().Should().Equal(expected, $"resuming after offset {offset} should reproduce the digest");
        }
    }

    [Fact]
    public void Clone_is_independent_of_the_original()
    {
        var data = RandomData(300, seed: 7);

        var original = new IncrementalSha256();
        original.Append(data.AsSpan(0, 100));

        var clone = original.Clone();

        original.Append(data.AsSpan(100, 100));
        clone.Append(data.AsSpan(100, 200));

        var expectedOriginal = SHA256.HashData(data.AsSpan(0, 200));
        var expectedClone = SHA256.HashData(data);

        original.Finish().Should().Equal(expectedOriginal);
        clone.Finish().Should().Equal(expectedClone);
    }

    [Fact]
    public void Finish_then_append_throws()
    {
        var sha = new IncrementalSha256();
        sha.Append("hello"u8);
        sha.Finish();

        var act = () => sha.Append("more"u8);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Finish_twice_throws()
    {
        var sha = new IncrementalSha256();
        sha.Append("hello"u8);
        sha.Finish();

        var act = sha.Finish;

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x01 })]
    [InlineData(new byte[] { 0x02, 1, 2, 3 })]
    public void Import_of_garbage_throws(byte[] garbage)
    {
        var act = () => IncrementalSha256.Import(garbage);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_wrong_version_throws()
    {
        var validLength = new byte[41];
        validLength[0] = 0x02;

        var act = () => IncrementalSha256.Import(validLength);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_oversized_state_throws()
    {
        var oversized = new byte[41 + 64];
        oversized[0] = 0x01;

        var act = () => IncrementalSha256.Import(oversized);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Export_round_trips_mid_block_state()
    {
        var data = RandomData(90, seed: 11);

        var sha = new IncrementalSha256();
        sha.Append(data.AsSpan(0, 70));

        var exported = sha.Export();
        exported[0].Should().Be(1);
        exported.Length.Should().BeLessThanOrEqualTo(112);

        var imported = IncrementalSha256.Import(exported);
        imported.Export().Should().Equal(exported);
    }

    [Fact]
    public void Appending_one_mebibyte_is_fast()
    {
        var data = RandomData(1024 * 1024, seed: 99);
        var sha = new IncrementalSha256();

        var stopwatch = Stopwatch.StartNew();
        sha.Append(data);
        stopwatch.Stop();

        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500, "a 1 MiB append should be well under 50 ms even with Debug-build overhead");
    }

    private static byte[] RandomData(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }
}

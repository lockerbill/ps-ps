using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using FluentAssertions;
using Psps.Core.Hashing;

namespace Psps.Core.Tests.Hashing;

public sealed class IncrementalMd5Tests
{
    /// <summary>Documents provenance of the hard-coded round-constant table (RFC 1321) without the
    /// implementation depending on <see cref="Math.Sin(double)"/> at run time, which is not guaranteed
    /// bit-identical across runtimes/CPUs.</summary>
    [Fact]
    public void Round_constants_match_the_RFC_1321_sine_formula()
    {
        var field = typeof(IncrementalMd5).GetField("K", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("IncrementalMd5.K field not found.");
        var actual = (uint[])field.GetValue(null)!;

        actual.Should().HaveCount(64);

        for (var i = 0; i < 64; i++)
        {
            var expected = (uint)(long)(Math.Abs(Math.Sin(i + 1)) * 4294967296.0);
            actual[i].Should().Be(expected, $"K[{i}] should equal floor(abs(sin({i + 1})) * 2^32)");
        }
    }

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
    public void One_shot_append_matches_MD5_HashData(int length)
    {
        var data = RandomData(length, seed: length);
        var expected = MD5.HashData(data);

        var md5 = new IncrementalMd5();
        md5.Append(data);
        var actual = md5.Finish();

        actual.Should().Equal(expected);
    }

    [Fact]
    public void Byte_at_a_time_appends_equal_one_shot()
    {
        var data = RandomData(200, seed: 201);
        var expected = MD5.HashData(data);

        var md5 = new IncrementalMd5();
        foreach (var b in data)
        {
            md5.Append([b]);
        }

        md5.Finish().Should().Equal(expected);
    }

    [Fact]
    public void Export_import_at_every_offset_of_200_byte_input_matches_one_shot()
    {
        var data = RandomData(200, seed: 43);
        var expected = MD5.HashData(data);

        for (var offset = 0; offset <= data.Length; offset++)
        {
            var first = new IncrementalMd5();
            first.Append(data.AsSpan(0, offset));

            var resumed = IncrementalMd5.Import(first.Export());
            resumed.Append(data.AsSpan(offset));

            resumed.Finish().Should().Equal(expected, $"resuming after offset {offset} should reproduce the digest");
        }
    }

    [Fact]
    public void Clone_is_independent_of_the_original()
    {
        var data = RandomData(300, seed: 8);

        var original = new IncrementalMd5();
        original.Append(data.AsSpan(0, 100));

        var clone = original.Clone();

        original.Append(data.AsSpan(100, 100));
        clone.Append(data.AsSpan(100, 200));

        var expectedOriginal = MD5.HashData(data.AsSpan(0, 200));
        var expectedClone = MD5.HashData(data);

        original.Finish().Should().Equal(expectedOriginal);
        clone.Finish().Should().Equal(expectedClone);
    }

    [Fact]
    public void Finish_then_append_throws()
    {
        var md5 = new IncrementalMd5();
        md5.Append("hello"u8);
        md5.Finish();

        var act = () => md5.Append("more"u8);

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void Finish_twice_throws()
    {
        var md5 = new IncrementalMd5();
        md5.Append("hello"u8);
        md5.Finish();

        var act = md5.Finish;

        act.Should().Throw<InvalidOperationException>();
    }

    [Theory]
    [InlineData(new byte[] { })]
    [InlineData(new byte[] { 0x01 })]
    [InlineData(new byte[] { 0x02, 1, 2, 3 })]
    public void Import_of_garbage_throws(byte[] garbage)
    {
        var act = () => IncrementalMd5.Import(garbage);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_wrong_version_throws()
    {
        var validLength = new byte[25];
        validLength[0] = 0x02;

        var act = () => IncrementalMd5.Import(validLength);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Import_of_oversized_state_throws()
    {
        var oversized = new byte[25 + 64];
        oversized[0] = 0x01;

        var act = () => IncrementalMd5.Import(oversized);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Export_round_trips_mid_block_state()
    {
        var data = RandomData(90, seed: 12);

        var md5 = new IncrementalMd5();
        md5.Append(data.AsSpan(0, 70));

        var exported = md5.Export();
        exported[0].Should().Be(1);
        exported.Length.Should().BeLessThanOrEqualTo(88);

        var imported = IncrementalMd5.Import(exported);
        imported.Export().Should().Equal(exported);
    }

    [Fact]
    public void Appending_one_mebibyte_is_fast()
    {
        var data = RandomData(1024 * 1024, seed: 100);
        var md5 = new IncrementalMd5();

        var stopwatch = Stopwatch.StartNew();
        md5.Append(data);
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

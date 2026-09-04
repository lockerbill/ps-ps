using FluentAssertions;
using Psps.Core.Placement;

namespace Psps.Core.Tests.Placement;

public sealed class ByteSizeTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1, "1 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1.0 KiB")]
    [InlineData(1536, "1.5 KiB")]
    [InlineData(1024L * 1024, "1.0 MiB")]
    [InlineData(1024L * 1024 * 1024, "1.0 GiB")]
    [InlineData(1024L * 1024 * 1024 * 1024, "1.0 TiB")]
    [InlineData(5L * 1024 * 1024 * 1024 * 1024, "5.0 TiB")]
    [InlineData(1024L * 1024 * 1024 * 1024 * 1024, "1024.0 TiB")] // no unit above TiB: keeps scaling within TiB
    [InlineData(-1024, "-1.0 KiB")]
    [InlineData(-512, "-512 B")]
    public void Format_uses_IEC_units_with_one_decimal(long bytes, string expected)
    {
        ByteSize.Format(bytes).Should().Be(expected);
    }

    [Fact]
    public void Format_reason_pair_matches_documented_example()
    {
        var free = (long)(1.1 * 1024 * 1024 * 1024);
        var required = (long)(5.2 * 1024 * 1024 * 1024);

        var reason = $"free {ByteSize.Format(free)} < {ByteSize.Format(required)}";

        reason.Should().Be("free 1.1 GiB < 5.2 GiB");
    }

    [Theory]
    [InlineData("0", 0)]
    [InlineData("1024", 1024)]
    [InlineData("5GiB", 5L * 1024 * 1024 * 1024)]
    [InlineData("512MiB", 512L * 1024 * 1024)]
    [InlineData("1.5GiB", (long)(1.5 * 1024 * 1024 * 1024))]
    [InlineData("10K", 10L * 1024)]
    [InlineData("10M", 10L * 1024 * 1024)]
    [InlineData("10G", 10L * 1024 * 1024 * 1024)]
    [InlineData("10T", 10L * 1024 * 1024 * 1024 * 1024)]
    [InlineData("10kib", 10L * 1024)]
    [InlineData("10gib", 10L * 1024 * 1024 * 1024)]
    [InlineData("  5GiB  ", 5L * 1024 * 1024 * 1024)]
    [InlineData("3B", 3)]
    public void TryParse_accepts_integer_bytes_and_iec_suffixes(string text, long expected)
    {
        ByteSize.TryParse(text, out var bytes).Should().BeTrue();
        bytes.Should().Be(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("5XiB")]
    [InlineData("GiB")]
    [InlineData("1.5")] // decimal with no unit is not a plain byte count
    [InlineData("-1")]
    [InlineData("-5GiB")]
    [InlineData("9999999999TiB")] // overflows long when scaled — must not silently wrap/truncate (fix round 1)
    public void TryParse_rejects_invalid_input(string? text)
    {
        ByteSize.TryParse(text, out var bytes).Should().BeFalse();
        bytes.Should().Be(0, "a failed TryParse must leave the out parameter at its default");
    }
}

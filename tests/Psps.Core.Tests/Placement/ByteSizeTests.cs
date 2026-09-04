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
}

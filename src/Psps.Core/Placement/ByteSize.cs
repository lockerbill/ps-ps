using System.Globalization;

namespace Psps.Core.Placement;

/// <summary>Formats byte counts using IEC binary units (B, KiB, MiB, GiB, TiB) with one decimal place
/// (bytes shown as a whole number). Shared by <see cref="PlacementEngine"/> rejection reasons and the
/// rules CLI (M2 task 4).</summary>
public static class ByteSize
{
    private static readonly string[] Units = ["B", "KiB", "MiB", "GiB", "TiB"];

    public static string Format(long bytes)
    {
        var negative = bytes < 0;
        var value = Math.Abs((double)bytes);
        var unitIndex = 0;

        while (value >= 1024 && unitIndex < Units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        var magnitude = unitIndex == 0
            ? ((long)value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.0", CultureInfo.InvariantCulture);

        return (negative ? "-" : "") + magnitude + " " + Units[unitIndex];
    }
}

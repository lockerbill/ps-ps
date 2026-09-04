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

    /// <summary>Parses an integer byte count (e.g. <c>"0"</c>, <c>"5242880"</c>) or a decimal IEC size (e.g.
    /// <c>"5GiB"</c>, <c>"512MiB"</c>, <c>"1.5GiB"</c>). The single-letter forms <c>K</c>/<c>M</c>/<c>G</c>/<c>T</c>
    /// are accepted as synonyms for <c>KiB</c>/<c>MiB</c>/<c>GiB</c>/<c>TiB</c> (binary, not decimal, multiples);
    /// units are case-insensitive. Shared by the rules CLI (M2 task 4) and <c>partition add --capacity</c>.</summary>
    public static bool TryParse(string? text, out long bytes)
    {
        bytes = 0;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var trimmed = text.Trim();

        var digitsEnd = 0;
        while (digitsEnd < trimmed.Length && (char.IsAsciiDigit(trimmed[digitsEnd]) || trimmed[digitsEnd] == '.'))
        {
            digitsEnd++;
        }

        var numberPart = trimmed[..digitsEnd];
        var unitPart = trimmed[digitsEnd..].Trim();

        if (numberPart.Length == 0)
        {
            return false;
        }

        if (unitPart.Length == 0)
        {
            // No unit: plain byte count, integer only.
            return long.TryParse(numberPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out bytes);
        }

        var multiplier = unitPart.ToUpperInvariant() switch
        {
            "B" => 1L,
            "K" or "KIB" => 1L << 10,
            "M" or "MIB" => 1L << 20,
            "G" or "GIB" => 1L << 30,
            "T" or "TIB" => 1L << 40,
            _ => -1L,
        };

        if (multiplier < 0)
        {
            return false;
        }

        if (!double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return false;
        }

        bytes = (long)(number * multiplier);
        return true;
    }
}

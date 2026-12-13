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
            // No unit: plain byte count, integer only. The digit/'.' scan above can never capture a leading
            // '-' (or '+'), so a negative or explicitly-signed value never reaches here — numberPart would
            // already be empty and the check above would have returned false — but NumberStyles.None is used
            // anyway rather than relying on that as the only guard.
            return long.TryParse(numberPart, NumberStyles.None, CultureInfo.InvariantCulture, out bytes);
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

        var scaled = number * multiplier;

        // A plain (long) cast of a double that is NaN, infinite, or outside the long range is an unspecified
        // value per the C# spec (ECMA-334 §10.2.3) rather than a thrown exception — so an input like
        // "9999999999TiB" would otherwise silently produce garbage instead of failing. Comparing in double
        // against a value safely below long.MaxValue (9_223_372_036_854_775_807) before ever casting catches
        // that (M2.4 fix-round-1 ruling); negative is redundant with the leading-sign guard above but kept
        // explicit since a future refactor of the digit scan could otherwise let one slip through silently.
        if (double.IsNaN(scaled) || double.IsInfinity(scaled) || scaled < 0 || scaled > 9.2e18)
        {
            return false;
        }

        bytes = (long)Math.Round(scaled, MidpointRounding.AwayFromZero);
        return true;
    }
}

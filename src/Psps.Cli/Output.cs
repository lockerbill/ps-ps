using System.Globalization;
using System.Text.Json;
using Psps.Client;

namespace Psps.Cli;

/// <summary>Shared human/JSON output helpers.</summary>
public static class Output
{
    private static readonly JsonSerializerOptions JsonOptions = new(ClientJson.Options) { WriteIndented = true };

    public static void WriteJson<T>(TextWriter writer, T value) =>
        writer.WriteLine(JsonSerializer.Serialize(value, JsonOptions));

    /// <summary><c>yyyy-MM-dd HH:mm</c>, UTC (contracts.md "CLI shapes": <c>ls -l</c> mtime column).</summary>
    public static string FormatMtime(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    public static string FormatOptionalSize(long? value) =>
        value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "-";
}

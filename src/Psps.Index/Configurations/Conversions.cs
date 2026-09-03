using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Psps.Index.Configurations;

/// <summary>Shared EF Core value converters for the mappings DS §3.2 requires: DateTimeOffset ⇄ unix-ms
/// INTEGER, enums ⇄ lowercase text, and <see cref="Psps.Core.Domain.Partition.Tags"/> ⇄ JSON array text.</summary>
internal static class Conversions
{
    public static readonly ValueConverter<DateTimeOffset, long> DateTimeOffsetToUnixMs = new(
        v => v.ToUnixTimeMilliseconds(),
        v => DateTimeOffset.FromUnixTimeMilliseconds(v));

    public static readonly ValueConverter<DateTimeOffset?, long?> NullableDateTimeOffsetToUnixMs = new(
        v => v.HasValue ? v.Value.ToUnixTimeMilliseconds() : null,
        v => v.HasValue ? DateTimeOffset.FromUnixTimeMilliseconds(v.Value) : null);

    public static readonly ValueConverter<List<string>, string> StringListToJson = new(
        v => JsonSerializer.Serialize(v, JsonOptions),
        v => JsonSerializer.Deserialize<List<string>>(v, JsonOptions) ?? new List<string>());

    public static readonly ValueComparer<List<string>> StringListComparer = new(
        (a, b) => (a ?? new List<string>()).SequenceEqual(b ?? new List<string>(), StringComparer.Ordinal),
        v => v.Aggregate(0, (hash, s) => HashCode.Combine(hash, s.GetHashCode(StringComparison.Ordinal))),
        v => v.ToList());

    private static readonly JsonSerializerOptions JsonOptions = new();

    /// <summary>Stores <typeparamref name="TEnum"/> as its lowercase name, e.g. PartitionState.ReadOnly ⇄ "readonly".</summary>
    public static ValueConverter<TEnum, string> EnumToLowerText<TEnum>()
        where TEnum : struct, Enum =>
        new(
            v => v.ToString().ToLowerInvariant(),
            v => Enum.Parse<TEnum>(v, ignoreCase: true));
}

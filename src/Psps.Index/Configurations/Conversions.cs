using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Psps.Core.Domain;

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

    /// <summary>DS §3.2 spells two of these with a hyphen ("size-mismatch", "hash-mismatch"), which the
    /// generic lowercase mapping would store as "sizemismatch"/"hashmismatch". Explicit map instead of a
    /// naming convention, so the wire/DB text is never an accident of the C# identifier.
    ///
    /// <para>No data migration is needed: M1 only ever wrote "ok" (the default), and nothing sets the
    /// mismatch statuses until the size-mismatch flagging added alongside this — so no existing row can
    /// carry the old spelling.</para></summary>
    public static ValueConverter<VerifyStatus, string> VerifyStatusToText { get; } = new(
        v => VerifyStatusText(v),
        v => ParseVerifyStatus(v));

    private static string VerifyStatusText(VerifyStatus status) => status switch
    {
        VerifyStatus.Ok => "ok",
        VerifyStatus.Missing => "missing",
        VerifyStatus.SizeMismatch => "size-mismatch",
        VerifyStatus.HashMismatch => "hash-mismatch",
        VerifyStatus.Unverifiable => "unverifiable",
        _ => status.ToString().ToLowerInvariant(),
    };

    private static VerifyStatus ParseVerifyStatus(string text) => text switch
    {
        "ok" => VerifyStatus.Ok,
        "missing" => VerifyStatus.Missing,
        "size-mismatch" => VerifyStatus.SizeMismatch,
        "hash-mismatch" => VerifyStatus.HashMismatch,
        "unverifiable" => VerifyStatus.Unverifiable,
        _ => Enum.Parse<VerifyStatus>(text.Replace("-", "", StringComparison.Ordinal), ignoreCase: true),
    };
}

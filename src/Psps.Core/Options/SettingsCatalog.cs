using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using Cronos;
using Psps.Core.Placement;

namespace Psps.Core.Options;

/// <summary>Validates and normalises one submitted value. Returns false with <paramref name="problem"/> set
/// when the value is not acceptable; otherwise <paramref name="normalized"/> is the canonical JSON to store in
/// the <c>settings</c> table (and, via <see cref="SettingsCatalog.ToConfigurationValue"/>, to hand the
/// configuration system).</summary>
public delegate bool TryNormalizeSetting(JsonNode? value, out JsonNode? normalized, out string? problem);

/// <summary>One runtime-tunable setting (FS §18, DS §12): its dotted API key, the configuration path the
/// value binds to on <see cref="PspsOptions"/>, how to render the effective value for <c>GET /v1/config</c>,
/// and how to validate a submitted one.</summary>
public sealed class SettingDefinition
{
    private readonly Func<PspsOptions, JsonNode?> _format;
    private readonly TryNormalizeSetting _normalize;

    internal SettingDefinition(string key, string configPath, string typeHint, Func<PspsOptions, JsonNode?> format, TryNormalizeSetting normalize)
    {
        Key = key;
        ConfigPath = configPath;
        TypeHint = typeHint;
        _format = format;
        _normalize = normalize;
    }

    /// <summary>Dotted API key, e.g. <c>trash.retention</c>.</summary>
    public string Key { get; }

    /// <summary>Configuration path the value binds to, e.g. <c>Trash:Retention</c>.</summary>
    public string ConfigPath { get; }

    /// <summary>Human hint used in validation problems, e.g. <c>duration</c>, <c>size</c>.</summary>
    public string TypeHint { get; }

    /// <summary>The effective value as the JSON <c>GET /v1/config</c> returns.</summary>
    public JsonNode? Format(PspsOptions options) => _format(options);

    /// <inheritdoc cref="TryNormalizeSetting"/>
    public bool TryNormalize(JsonNode? value, out JsonNode? normalized, out string? problem) =>
        _normalize(value, out normalized, out problem);
}

/// <summary>The complete list of settings <c>GET/PATCH /v1/config</c> and <c>psps config get|set</c> expose
/// (FS §18's runtime-tunable subset). Everything else in <see cref="PspsOptions"/> — listen address, master
/// key, provider OAuth clients — is start-time only and deliberately absent: a settings row for it would be
/// silently ignored, so it is refused as an unknown key instead.
///
/// <para>Values are accepted leniently and stored canonically: durations may arrive as ISO-8601
/// (<c>P7D</c>, <c>PT5M</c>) or .NET <c>d.hh:mm:ss</c> and are stored as the latter (the only form
/// <c>IConfiguration</c>'s binder understands); sizes may arrive as IEC strings (<c>512MiB</c>) or plain byte
/// counts and are stored as a number; every scalar may also arrive as a JSON string, because
/// <c>psps config set</c> has no way to know the type of the key it is given.</para></summary>
public static class SettingsCatalog
{
    public static IReadOnlyList<SettingDefinition> All { get; } =
    [
        Duration("trash.retention", "Trash:Retention", o => o.Trash.Retention, TimeSpan.FromMinutes(1)),
        Number("placement.defaultHeadroomPercent", "Placement:DefaultHeadroomPercent", o => o.Placement.DefaultHeadroomPercent, 0, 50),
        Size("placement.defaultHeadroomBytes", "Placement:DefaultHeadroomBytes", o => o.Placement.DefaultHeadroomBytes, 0),
        Text("dedup.mode", "Dedup:Mode", o => o.Dedup.Mode, ["reference", "off"]),
        Duration("health.interval", "Health:Interval", o => o.Health.Interval, TimeSpan.FromSeconds(10)),
        Size("upload.partBufferBytes", "Upload:PartBufferBytes", o => o.Upload.PartBufferBytes, 0),
        Duration("upload.sessionTtl", "Upload:SessionTtl", o => o.Upload.SessionTtl, TimeSpan.FromMinutes(1)),
        Cron("upload.cleanupSchedule", "Upload:CleanupSchedule", o => o.Upload.CleanupSchedule),
        Cron("trash.purgeSchedule", "Trash:PurgeSchedule", o => o.Trash.PurgeSchedule),
        Integer("jobs.maxConcurrent", "Jobs:MaxConcurrent", o => o.Jobs.MaxConcurrent, 1, 64),
        Size("jobs.maxBytesPerSecond", "Jobs:MaxBytesPerSecond", o => o.Jobs.MaxBytesPerSecond, 0),
        Cron("index.snapshotSchedule", "Index:SnapshotSchedule", o => o.Index.SnapshotSchedule),
        Integer("index.snapshotsToKeep", "Index:SnapshotsToKeep", o => o.Index.SnapshotsToKeep, 1, 365),
        Cron("integrity.metadataScrubSchedule", "Integrity:MetadataScrubSchedule", o => o.Integrity.MetadataScrubSchedule),
        Cron("integrity.fullScrubSchedule", "Integrity:FullScrubSchedule", o => o.Integrity.FullScrubSchedule),
        Number("integrity.fullScrubSamplePercent", "Integrity:FullScrubSamplePercent", o => o.Integrity.FullScrubSamplePercent, 0, 100),
        Integer("share.rateLimitPerMinute", "Share:RateLimitPerMinute", o => o.Share.RateLimitPerMinute, 1, 10_000),
        Integer("share.tokenRateLimitPerMinute", "Share:TokenRateLimitPerMinute", o => o.Share.TokenRateLimitPerMinute, 1, 10_000),
        OptionalText("s3.virtualHostBase", "S3:VirtualHostBase", o => o.S3.VirtualHostBase),
    ];

    private static readonly Dictionary<string, SettingDefinition> ByKey =
        All.ToDictionary(d => d.Key, StringComparer.Ordinal);

    public static SettingDefinition? Find(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return ByKey.GetValueOrDefault(key);
    }

    /// <summary>The configuration string a stored <c>value_json</c> contributes: a JSON string yields its
    /// text (so a duration is handed over as <c>7.00:00:00</c>, not <c>"7.00:00:00"</c>), anything else its
    /// JSON rendering (<c>4</c>, <c>true</c>). Null yields null, which the caller treats as "no override".</summary>
    public static string? ToConfigurationValue(JsonNode? value) => value switch
    {
        null => null,
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => value.ToJsonString(),
    };

    // ---- definition builders ----

    private static SettingDefinition Duration(string key, string path, Func<PspsOptions, TimeSpan> read, TimeSpan min) =>
        new(
            key,
            path,
            "duration",
            options => JsonValue.Create(read(options).ToString()),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) || !TryParseDuration(text, out var parsed))
                {
                    problem = $"{key}: expected a duration (ISO-8601 like P7D/PT5M, or d.hh:mm:ss).";
                    return false;
                }

                if (parsed < min)
                {
                    problem = $"{key}: must be at least {min}.";
                    return false;
                }

                normalized = JsonValue.Create(parsed.ToString());
                problem = null;
                return true;
            });

    private static SettingDefinition Size(string key, string path, Func<PspsOptions, long> read, long min) =>
        new(
            key,
            path,
            "size",
            options => JsonValue.Create(read(options)),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) || !ByteSize.TryParse(text, out var bytes))
                {
                    problem = $"{key}: expected a byte count or an IEC size like 512MiB.";
                    return false;
                }

                if (bytes < min)
                {
                    problem = $"{key}: must be at least {min.ToString(CultureInfo.InvariantCulture)}.";
                    return false;
                }

                normalized = JsonValue.Create(bytes);
                problem = null;
                return true;
            });

    private static SettingDefinition Integer(string key, string path, Func<PspsOptions, int> read, int min, int max) =>
        new(
            key,
            path,
            "integer",
            options => JsonValue.Create(read(options)),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) ||
                    !int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    problem = $"{key}: expected an integer.";
                    return false;
                }

                if (parsed < min || parsed > max)
                {
                    problem = $"{key}: must be between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.";
                    return false;
                }

                normalized = JsonValue.Create(parsed);
                problem = null;
                return true;
            });

    private static SettingDefinition Number(string key, string path, Func<PspsOptions, double> read, double min, double max) =>
        new(
            key,
            path,
            "number",
            options => JsonValue.Create(read(options)),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) ||
                    !double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) ||
                    double.IsNaN(parsed) || double.IsInfinity(parsed))
                {
                    problem = $"{key}: expected a number.";
                    return false;
                }

                if (parsed < min || parsed > max)
                {
                    problem = $"{key}: must be between {min.ToString(CultureInfo.InvariantCulture)} and {max.ToString(CultureInfo.InvariantCulture)}.";
                    return false;
                }

                normalized = JsonValue.Create(parsed);
                problem = null;
                return true;
            });

    /// <summary>A string setting that may legitimately be unset: <c>GET /v1/config</c> renders it as JSON
    /// null, and there is no allowed-value list to check it against. Clearing it is done by removing the
    /// settings row, the same as every other key, so an empty submitted value is refused rather than stored
    /// as "".</summary>
    private static SettingDefinition OptionalText(string key, string path, Func<PspsOptions, string?> read) =>
        new(
            key,
            path,
            "string",
            options => read(options) is { } value ? JsonValue.Create(value) : null,
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) || string.IsNullOrWhiteSpace(text))
                {
                    problem = $"{key}: expected a non-empty string.";
                    return false;
                }

                normalized = JsonValue.Create(text.Trim());
                problem = null;
                return true;
            });

    /// <summary>A schedule. Validated here rather than at the point of use, because the point of use is a
    /// background loop: a cron expression that only fails when the scheduler next ticks is a setting that was
    /// accepted with a 200 and then silently stopped a job from ever running. Standard five-field crontab
    /// syntax — no seconds column, which is what <c>Cronos</c> calls <see cref="CronFormat.Standard"/>.</summary>
    private static SettingDefinition Cron(string key, string path, Func<PspsOptions, string> read) =>
        new(
            key,
            path,
            "cron",
            options => JsonValue.Create(read(options)),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) || string.IsNullOrWhiteSpace(text))
                {
                    problem = $"{key}: expected a cron expression with five fields, e.g. \"0 4 * * *\".";
                    return false;
                }

                var trimmed = text.Trim();
                try
                {
                    CronExpression.Parse(trimmed, CronFormat.Standard);
                }
                catch (CronFormatException ex)
                {
                    problem = $"{key}: not a valid five-field cron expression ({ex.Message.TrimEnd('.')}).";
                    return false;
                }

                normalized = JsonValue.Create(trimmed);
                problem = null;
                return true;
            });

    private static SettingDefinition Text(string key, string path, Func<PspsOptions, string> read, IReadOnlyList<string>? allowed) =>
        new(
            key,
            path,
            allowed is null ? "string" : string.Join("|", allowed),
            options => JsonValue.Create(read(options)),
            (JsonNode? value, out JsonNode? normalized, out string? problem) =>
            {
                normalized = null;
                if (!TryText(value, out var text) || string.IsNullOrWhiteSpace(text))
                {
                    problem = $"{key}: expected a non-empty string.";
                    return false;
                }

                var trimmed = text.Trim();
                if (allowed is not null && !allowed.Contains(trimmed, StringComparer.Ordinal))
                {
                    problem = $"{key}: must be one of {string.Join(", ", allowed)}.";
                    return false;
                }

                normalized = JsonValue.Create(trimmed);
                problem = null;
                return true;
            });

    // ---- shared parsing ----

    /// <summary>Every scalar JSON kind reduced to text: <c>psps config set</c> can only ever send a string,
    /// while a JSON client naturally sends <c>4</c> or <c>true</c>, and both must be accepted for the same
    /// key.</summary>
    private static bool TryText(JsonNode? node, out string text)
    {
        text = string.Empty;
        if (node is not JsonValue value)
        {
            return false;
        }

        switch (value.GetValueKind())
        {
            case JsonValueKind.String:
                text = value.GetValue<string>();
                return true;
            case JsonValueKind.Number:
                text = value.ToJsonString();
                return true;
            case JsonValueKind.True:
                text = "true";
                return true;
            case JsonValueKind.False:
                text = "false";
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseDuration(string text, out TimeSpan value)
    {
        value = default;
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            return false;
        }

        // ISO-8601 durations ("P7D", "PT5M") are what FS §18 writes and what a human types; the .NET binder
        // only understands "d.hh:mm:ss", which is why everything is stored in that form.
        if (trimmed[0] is 'P' or 'p' || trimmed.StartsWith("-P", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                value = XmlConvert.ToTimeSpan(trimmed.ToUpperInvariant());
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        return TimeSpan.TryParse(trimmed, CultureInfo.InvariantCulture, out value);
    }
}

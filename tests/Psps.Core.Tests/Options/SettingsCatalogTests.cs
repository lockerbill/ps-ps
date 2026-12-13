using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Psps.Core.Options;

namespace Psps.Core.Tests.Options;

/// <summary>The runtime-tunable key table (FS §18, DS §12): what each key accepts, what it refuses, and the
/// canonical form it is stored in — the form <c>IConfiguration</c>'s binder has to be able to read back.</summary>
public sealed class SettingsCatalogTests
{
    [Fact]
    public void Catalog_covers_exactly_the_fs_18_runtime_tunable_keys()
    {
        SettingsCatalog.All.Select(d => d.Key).Should().BeEquivalentTo(
        [
            "trash.retention",
            "placement.defaultHeadroomPercent",
            "placement.defaultHeadroomBytes",
            "dedup.mode",
            "health.interval",
            "upload.partBufferBytes",
            "upload.sessionTtl",
            "upload.cleanupSchedule",
            "trash.purgeSchedule",
            "jobs.maxConcurrent",
            "jobs.maxBytesPerSecond",
            "index.snapshotSchedule",
            "index.snapshotsToKeep",
            "integrity.metadataScrubSchedule",
            "integrity.fullScrubSchedule",
            "integrity.fullScrubSamplePercent",
            "share.rateLimitPerMinute",
            "share.tokenRateLimitPerMinute",
            "s3.virtualHostBase",
        ]);
    }

    [Fact]
    public void Every_config_path_binds_to_a_real_pspsoptions_property()
    {
        // A typo in a ConfigPath would be invisible at runtime: the settings row would load into the
        // configuration root and simply never reach PspsOptions. Walking the path proves the target exists.
        foreach (var definition in SettingsCatalog.All)
        {
            var type = typeof(PspsOptions);
            foreach (var segment in definition.ConfigPath.Split(':'))
            {
                var property = type.GetProperty(segment);
                property.Should().NotBeNull($"'{definition.ConfigPath}' should name real PspsOptions properties");
                type = property!.PropertyType;
            }
        }
    }

    /// <summary>Every key renders its effective value for <c>GET /v1/config</c>. The one exception is a key
    /// FS §18 documents as <em>unset</em> by default: it renders JSON null, which is the honest answer and
    /// what <c>ConfigEntryJson.Value</c> is nullable for.</summary>
    [Fact]
    public void Defaults_are_reported_for_every_key()
    {
        var unsetByDefault = new[] { "s3.virtualHostBase" };
        var options = new PspsOptions();

        foreach (var definition in SettingsCatalog.All)
        {
            if (unsetByDefault.Contains(definition.Key, StringComparer.Ordinal))
            {
                definition.Format(options).Should().BeNull($"'{definition.Key}' is unset by default");
                continue;
            }

            definition.Format(options).Should().NotBeNull($"'{definition.Key}' should render a default value");
        }
    }

    [Fact]
    public void A_virtual_host_base_is_stored_trimmed_and_an_empty_one_is_refused()
    {
        var definition = SettingsCatalog.Find("s3.virtualHostBase")!;

        definition.TryNormalize(JsonValue.Create(" s3.example.com "), out var normalized, out _).Should().BeTrue();
        normalized!.ToJsonString().Should().Be("\"s3.example.com\"");

        definition.TryNormalize(JsonValue.Create("  "), out _, out var problem).Should().BeFalse();
        problem.Should().Contain("non-empty");

        definition.Format(new PspsOptions { S3 = new S3Options { VirtualHostBase = "s3.example.com" } })!
            .ToJsonString().Should().Be("\"s3.example.com\"");
    }

    [Theory]
    [InlineData("trash.retention", "P7D", "\"7.00:00:00\"")]
    [InlineData("trash.retention", "7.00:00:00", "\"7.00:00:00\"")]
    [InlineData("trash.retention", "PT90M", "\"01:30:00\"")]
    [InlineData("health.interval", "PT30S", "\"00:00:30\"")]
    [InlineData("upload.sessionTtl", "PT1H", "\"01:00:00\"")]
    [InlineData("placement.defaultHeadroomBytes", "1GiB", "1073741824")]
    [InlineData("placement.defaultHeadroomBytes", "0", "0")]
    [InlineData("upload.partBufferBytes", "512MiB", "536870912")]
    [InlineData("jobs.maxBytesPerSecond", "10MiB", "10485760")]
    [InlineData("jobs.maxConcurrent", "8", "8")]
    [InlineData("index.snapshotsToKeep", "30", "30")]
    [InlineData("share.rateLimitPerMinute", "120", "120")]
    [InlineData("placement.defaultHeadroomPercent", "5", "5")]
    [InlineData("integrity.fullScrubSamplePercent", "12.5", "12.5")]
    [InlineData("dedup.mode", "off", "\"off\"")]
    [InlineData("index.snapshotSchedule", "0 4 * * *", "\"0 4 * * *\"")]
    [InlineData("trash.purgeSchedule", "  0 5 * * *  ", "\"0 5 * * *\"")]
    [InlineData("upload.cleanupSchedule", "*/15 * * * *", "\"*/15 * * * *\"")]
    [InlineData("integrity.metadataScrubSchedule", "30 2 * * 1-5", "\"30 2 * * 1-5\"")]
    public void Accepted_values_are_stored_in_canonical_json(string key, string input, string expectedJson)
    {
        var definition = SettingsCatalog.Find(key)!;

        definition.TryNormalize(JsonValue.Create(input), out var normalized, out var problem).Should().BeTrue(problem);
        normalized!.ToJsonString().Should().Be(expectedJson);
    }

    [Theory]
    [InlineData("trash.retention", "yesterday")]
    [InlineData("trash.retention", "PT30S")]              // below the 1-minute floor
    [InlineData("health.interval", "PT1S")]               // below the 10-second floor
    [InlineData("upload.sessionTtl", "PT10S")]
    [InlineData("placement.defaultHeadroomPercent", "80")]
    [InlineData("placement.defaultHeadroomPercent", "-1")]
    [InlineData("placement.defaultHeadroomBytes", "-5")]
    [InlineData("placement.defaultHeadroomBytes", "lots")]
    [InlineData("dedup.mode", "maybe")]
    [InlineData("jobs.maxConcurrent", "0")]
    [InlineData("jobs.maxConcurrent", "65")]
    [InlineData("jobs.maxConcurrent", "4.5")]
    [InlineData("index.snapshotsToKeep", "0")]
    [InlineData("index.snapshotsToKeep", "366")]
    [InlineData("integrity.fullScrubSamplePercent", "101")]
    [InlineData("share.rateLimitPerMinute", "0")]
    [InlineData("share.rateLimitPerMinute", "10001")]
    [InlineData("index.snapshotSchedule", "   ")]
    [InlineData("index.snapshotSchedule", "0 4 * *")]                 // four fields, not five
    [InlineData("index.snapshotSchedule", "0 4 * * * *")]             // six: seconds are not accepted
    [InlineData("trash.purgeSchedule", "every day at four")]
    [InlineData("trash.purgeSchedule", "99 4 * * *")]
    [InlineData("upload.cleanupSchedule", "*/0 * * * *")]
    [InlineData("integrity.metadataScrubSchedule", "0 3 * * 9")]
    [InlineData("integrity.fullScrubSchedule", "not a cron")]
    public void Refused_values_report_a_problem_naming_the_key(string key, string input)
    {
        var definition = SettingsCatalog.Find(key)!;

        definition.TryNormalize(JsonValue.Create(input), out var normalized, out var problem).Should().BeFalse();
        normalized.Should().BeNull();
        problem.Should().StartWith(key);
    }

    [Fact]
    public void A_json_number_is_accepted_where_a_string_is()
    {
        // The API is used both by `psps config set` (always a string) and by JSON clients (a number).
        var definition = SettingsCatalog.Find("jobs.maxConcurrent")!;

        definition.TryNormalize(JsonValue.Create(8), out var normalized, out _).Should().BeTrue();
        normalized!.ToJsonString().Should().Be("8");
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("{\"a\":1}")]
    public void A_non_scalar_value_is_refused(string json)
    {
        var definition = SettingsCatalog.Find("jobs.maxConcurrent")!;

        definition.TryNormalize(JsonNode.Parse(json), out _, out var problem).Should().BeFalse();
        problem.Should().NotBeNull();
    }

    [Fact]
    public void Stored_strings_reach_configuration_unquoted_and_numbers_as_digits()
    {
        // What SettingsConfigurationProvider hands the binder: "7.00:00:00" must not arrive with its quotes,
        // or TimeSpan binding fails.
        SettingsCatalog.ToConfigurationValue(JsonNode.Parse("\"7.00:00:00\"")).Should().Be("7.00:00:00");
        SettingsCatalog.ToConfigurationValue(JsonNode.Parse("1073741824")).Should().Be("1073741824");
        SettingsCatalog.ToConfigurationValue(null).Should().BeNull();
    }

    [Fact]
    public void Canonical_durations_round_trip_through_the_configuration_binder_format()
    {
        var definition = SettingsCatalog.Find("trash.retention")!;
        definition.TryNormalize(JsonValue.Create("P7D"), out var normalized, out _).Should().BeTrue();

        var configurationValue = SettingsCatalog.ToConfigurationValue(normalized)!;
        TimeSpan.Parse(configurationValue, System.Globalization.CultureInfo.InvariantCulture)
            .Should().Be(TimeSpan.FromDays(7));
    }

    [Fact]
    public void Unknown_keys_are_not_in_the_catalog()
    {
        SettingsCatalog.Find("server.listen").Should().BeNull();
        SettingsCatalog.Find("nope").Should().BeNull();
    }

    [Fact]
    public void Formatted_values_match_the_options_they_came_from()
    {
        var options = new PspsOptions();
        options.Trash.Retention = TimeSpan.FromDays(7);
        options.Jobs.MaxConcurrent = 9;

        SettingsCatalog.Find("trash.retention")!.Format(options)!.GetValue<string>().Should().Be("7.00:00:00");
        SettingsCatalog.Find("jobs.maxConcurrent")!.Format(options)!.GetValue<int>().Should().Be(9);
        SettingsCatalog.Find("dedup.mode")!.Format(options)!.GetValueKind().Should().Be(JsonValueKind.String);
    }
}

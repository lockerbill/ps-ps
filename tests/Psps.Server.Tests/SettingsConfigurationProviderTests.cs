using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using Psps.Server.Hosting;

namespace Psps.Server.Tests;

/// <summary><see cref="SettingsConfigurationProvider"/> in isolation (M2.5 fix round 1): what a failed read
/// does to the overrides already loaded, and how rows reach the configuration root. The row reader is injected
/// so a failure can be provoked without corrupting a real database.</summary>
public sealed class SettingsConfigurationProviderTests
{
    private static Dictionary<string, string?> Rows(params (string Key, string? ValueJson)[] rows) =>
        rows.ToDictionary(r => r.Key, r => r.ValueJson, StringComparer.Ordinal);

    [Fact]
    public void Rows_are_mapped_from_dotted_keys_to_configuration_paths()
    {
        var source = new SettingsConfigurationSource(() => Rows(
            ("trash.retention", "\"7.00:00:00\""),
            ("jobs.maxConcurrent", "16")));

        source.Provider.Load();

        source.Provider.TryGet("Trash:Retention", out var retention).Should().BeTrue();
        retention.Should().Be("7.00:00:00", "a JSON string reaches the binder unquoted");
        source.Provider.TryGet("Jobs:MaxConcurrent", out var concurrent).Should().BeTrue();
        concurrent.Should().Be("16");
    }

    [Fact]
    public void Rows_for_keys_that_are_not_runtime_tunable_are_ignored()
    {
        // The settings table must never be a back door into start-time configuration.
        var source = new SettingsConfigurationSource(() => Rows(
            ("server.listen", "\"http://0.0.0.0:9\""),
            ("nonsense", "1"),
            ("dedup.mode", "not json at all")));

        source.Provider.Load();

        source.Provider.TryGet("Server:Listen", out _).Should().BeFalse();
        source.Provider.TryGet("Dedup:Mode", out _).Should().BeFalse("an unparseable value is skipped, not fatal");
    }

    [Fact]
    public void Nothing_stored_yet_loads_an_empty_override_set()
    {
        // Null is what the real reader returns before the database or the table exists.
        var source = new SettingsConfigurationSource(() => null);

        source.Provider.Load();

        source.Provider.TryGet("Trash:Retention", out _).Should().BeFalse();
    }

    [Fact]
    public void Rows_that_appear_after_migrations_are_picked_up_by_a_reload()
    {
        // Exactly the first-start sequence: configuration is built before the index exists (no table → no
        // overrides), then StartupInitializer reloads once migrations have run.
        var migrated = false;
        var source = new SettingsConfigurationSource(() => migrated ? Rows(("trash.retention", "\"7.00:00:00\"")) : null);

        source.Provider.Load();
        source.Provider.TryGet("Trash:Retention", out _).Should().BeFalse();

        migrated = true;
        source.Provider.Reload();

        source.Provider.TryGet("Trash:Retention", out var retention).Should().BeTrue();
        retention.Should().Be("7.00:00:00");
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("io")]
    public void A_failed_read_keeps_the_overrides_already_loaded(string failure)
    {
        var calls = 0;
        var source = new SettingsConfigurationSource(() =>
        {
            calls++;
            return calls == 1
                ? Rows(("trash.retention", "\"7.00:00:00\""))
                : failure == "sqlite"
                    ? throw new SqliteException("database is locked", 5)
                    : throw new IOException("the file is in use");
        });

        source.Provider.Load();
        source.Provider.Reload();

        // Reverting to the file/env value because one read lost a race would silently undo the operator's
        // tuning until the next PATCH /v1/config or restart.
        source.Provider.TryGet("Trash:Retention", out var retention).Should().BeTrue();
        retention.Should().Be("7.00:00:00");
    }

    [Fact]
    public void A_failed_read_is_logged_once_a_logger_exists()
    {
        var logger = new RecordingLogger();
        var source = new SettingsConfigurationSource(() => throw new SqliteException("database is locked", 5));

        // The provider is built with the configuration, before the logging stack: the warning from that
        // window is held and flushed when PspsServer hands it a logger.
        source.Provider.Load();
        logger.Warnings.Should().BeEmpty();

        source.Provider.Logger = logger;

        logger.Warnings.Should().ContainSingle().Which.Should().Contain("database is locked");
    }

    [Fact]
    public void A_later_failure_is_logged_immediately()
    {
        var logger = new RecordingLogger();
        var source = new SettingsConfigurationSource(() => throw new SqliteException("database is locked", 5));
        source.Provider.Logger = logger;

        source.Provider.Reload();

        logger.Warnings.Should().ContainSingle();
    }

    [Fact]
    public void The_provider_supplies_values_to_a_configuration_root_and_signals_a_reload()
    {
        var migrated = false;
        var source = new SettingsConfigurationSource(() => migrated ? Rows(("trash.retention", "\"7.00:00:00\"")) : null);
        var configuration = new ConfigurationBuilder().Add(source).Build();
        var reloads = 0;
        ChangeToken.OnChange(configuration.GetReloadToken, () => reloads++);

        configuration["Trash:Retention"].Should().BeNull();

        migrated = true;
        source.Provider.Reload();

        configuration["Trash:Retention"].Should().Be("7.00:00:00");
        reloads.Should().Be(1, "the reload token is what re-binds IOptionsMonitor<PspsOptions>");
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}

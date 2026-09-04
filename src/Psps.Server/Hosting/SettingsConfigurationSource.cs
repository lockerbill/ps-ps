using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Psps.Core.Options;
using Psps.Index;

namespace Psps.Server.Hosting;

/// <summary>Re-reads the <c>settings</c> table into the configuration root. Implemented by
/// <see cref="SettingsConfigurationProvider"/> and registered as a singleton so
/// <c>PATCH /v1/config</c> can publish what it just wrote without knowing anything about configuration
/// plumbing.</summary>
public interface ISettingsReloader
{
    void Reload();
}

/// <summary>Reads the raw <c>settings</c> rows (<c>key</c> → <c>value_json</c>). Returns null when there is
/// nothing to read yet — no database file, or a database without the table because migrations have not run —
/// which is a legitimate "no overrides", not a failure. Anything genuinely wrong (a locked, corrupt or
/// unreadable database) throws, and <see cref="SettingsConfigurationProvider.Load"/> then keeps whatever it
/// had.</summary>
internal delegate IReadOnlyDictionary<string, string?>? SettingsRowReader();

/// <summary>Configuration source backed by the index's <c>settings</c> table (FS §18: "the settings table
/// overrides file/env"; DS §12). Registered LAST in <see cref="PspsServer"/>'s configuration build, so a
/// stored override beats <c>appsettings.json</c> and the environment.
///
/// <para>One deliberate exception: <c>PspsServer.BuildApp</c>'s <c>configure</c> callback runs after the
/// build, so an in-memory source a host (or <c>Psps.Server.Tests</c>) adds there still wins over a settings
/// row. That is what makes a test able to pin a setting regardless of what an earlier test wrote.</para></summary>
public sealed class SettingsConfigurationSource : IConfigurationSource
{
    public SettingsConfigurationSource(string dataDir) => Provider = new SettingsConfigurationProvider(dataDir);

    internal SettingsConfigurationSource(SettingsRowReader readRows) => Provider = new SettingsConfigurationProvider(readRows);

    public SettingsConfigurationProvider Provider { get; }

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
}

/// <inheritdoc cref="SettingsConfigurationSource"/>
public sealed class SettingsConfigurationProvider : ConfigurationProvider, ISettingsReloader
{
    private readonly SettingsRowReader _readRows;
    private ILogger? _logger;
    private string? _pendingWarning;

    public SettingsConfigurationProvider(string dataDir)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataDir);
        _readRows = () => ReadRows(dataDir);
    }

    internal SettingsConfigurationProvider(SettingsRowReader readRows) => _readRows = readRows;

    /// <summary>Set by <see cref="PspsServer.BuildApp"/> as soon as the host — and therefore the logging
    /// stack — exists. The provider is built long before that (configuration comes first), so a failure
    /// during the very first <see cref="Load"/> is held here and flushed the moment a logger arrives, rather
    /// than being dropped.</summary>
    public ILogger? Logger
    {
        get => _logger;
        set
        {
            _logger = value;
            if (value is not null && _pendingWarning is { } pending)
            {
                _pendingWarning = null;
                value.LogWarning("Could not read the settings table; runtime settings keep their previous values. {Reason}", pending);
            }
        }
    }

    /// <summary>Reads every row whose key is a known runtime-tunable (<see cref="SettingsCatalog"/>) and maps
    /// it to its configuration path — <c>trash.retention</c> → <c>Trash:Retention</c>. Rows for anything else
    /// are ignored: the settings table must never be a back door into start-time configuration.
    ///
    /// <para><see cref="Data"/> is replaced only after a fully successful read. A read that fails partway
    /// (a locked database under a busy writer, say) leaves every override exactly as it was and logs a
    /// warning: silently reverting the operator's tuning until the next <c>PATCH /v1/config</c> or restart
    /// would be far worse than serving values one reload out of date.</para>
    ///
    /// <para><see cref="ConfigurationProvider.Load"/> is synchronous by contract, so this uses the synchronous
    /// ADO.NET API rather than blocking on an async one. It is a single indexed SELECT of at most a few dozen
    /// rows, run at startup, after migrations, and after each <c>PATCH /v1/config</c>.</para></summary>
    public override void Load()
    {
        IReadOnlyDictionary<string, string?>? rows;
        try
        {
            rows = _readRows();
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            Warn($"{ex.GetType().Name}: {ex.Message}");
            return;
        }

        // Null means "nothing stored yet" (no database, or no table before migrations), which is an empty
        // override set rather than a failure — StartupInitializer reloads once migrations have run.
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        if (rows is not null)
        {
            foreach (var (key, valueJson) in rows)
            {
                if (SettingsCatalog.Find(key) is { } definition && ParseValue(valueJson) is { } text)
                {
                    data[definition.ConfigPath] = text;
                }
            }
        }

        Data = data;
    }

    /// <summary>Rebuilds <see cref="Data"/> and notifies the configuration root, which re-binds
    /// <c>IOptionsMonitor&lt;PspsOptions&gt;</c> (DS §12).</summary>
    public void Reload()
    {
        Load();
        OnReload();
    }

    private static IReadOnlyDictionary<string, string?>? ReadRows(string dataDir)
    {
        // Before the first migration there is no database at all; opening a connection would create an empty
        // file, so the absence is checked directly instead.
        var databasePath = Path.Combine(dataDir.TrimEnd('/', '\\'), "psps.db");
        if (!File.Exists(databasePath))
        {
            return null;
        }

        using var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(dataDir));
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value_json FROM settings";

        SqliteDataReader reader;
        try
        {
            reader = command.ExecuteReader();
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 1 && ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            // The file exists but the schema does not yet — a database created by a previous start that died
            // before migrations, or this very process reading configuration before its own StartupInitializer
            // has migrated. Genuinely "no overrides"; the post-migration reload picks the rows up.
            return null;
        }

        using (reader)
        {
            var rows = new Dictionary<string, string?>(StringComparer.Ordinal);
            while (reader.Read())
            {
                rows[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            return rows;
        }
    }

    private static string? ParseValue(string? valueJson)
    {
        if (string.IsNullOrEmpty(valueJson))
        {
            return null;
        }

        try
        {
            return SettingsCatalog.ToConfigurationValue(JsonNode.Parse(valueJson));
        }
        catch (System.Text.Json.JsonException)
        {
            // A hand-edited row that is not JSON: ignore it rather than failing the whole start.
            return null;
        }
    }

    private void Warn(string reason)
    {
        if (_logger is { } logger)
        {
            logger.LogWarning("Could not read the settings table; runtime settings keep their previous values. {Reason}", reason);
            return;
        }

        _pendingWarning = reason;
    }
}

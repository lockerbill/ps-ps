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

/// <summary>Configuration source backed by the index's <c>settings</c> table (FS §18: "the settings table
/// overrides file/env"; DS §12). Registered LAST in <see cref="PspsServer"/>'s configuration build, so a
/// stored override beats <c>appsettings.json</c> and the environment.
///
/// <para>One deliberate exception: <c>PspsServer.BuildApp</c>'s <c>configure</c> callback runs after the
/// build, so an in-memory source a host (or <c>Psps.Server.Tests</c>) adds there still wins over a settings
/// row. That is what makes a test able to pin a setting regardless of what an earlier test wrote.</para></summary>
public sealed class SettingsConfigurationSource(string dataDir) : IConfigurationSource
{
    public SettingsConfigurationProvider Provider { get; } = new(dataDir);

    public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider;
}

/// <inheritdoc cref="SettingsConfigurationSource"/>
public sealed class SettingsConfigurationProvider(string dataDir) : ConfigurationProvider, ISettingsReloader
{
    /// <summary>Reads every row whose key is a known runtime-tunable (<see cref="SettingsCatalog"/>) and maps
    /// it to its configuration path — <c>trash.retention</c> → <c>Trash:Retention</c>. Rows for anything else
    /// are ignored: the settings table must never be a back door into start-time configuration.
    ///
    /// <para><see cref="ConfigurationProvider.Load"/> is synchronous by contract, so this uses the synchronous
    /// ADO.NET API rather than blocking on an async one. It is a single indexed SELECT of at most a few dozen
    /// rows, run at startup and after each <c>PATCH /v1/config</c>.</para></summary>
    public override void Load()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // Before the first migration there is no database at all; opening a connection would create an empty
        // file, so the absence is checked directly instead. Nothing to load is the correct answer either way.
        var databasePath = Path.Combine(dataDir.TrimEnd('/', '\\'), "psps.db");
        if (File.Exists(databasePath))
        {
            try
            {
                using var connection = new SqliteConnection(IndexServiceCollectionExtensions.BuildConnectionString(dataDir));
                connection.Open();

                using var command = connection.CreateCommand();
                command.CommandText = "SELECT key, value_json FROM settings";
                using var reader = command.ExecuteReader();

                while (reader.Read())
                {
                    var key = reader.GetString(0);
                    if (SettingsCatalog.Find(key) is not { } definition)
                    {
                        continue;
                    }

                    if (ParseValue(reader.IsDBNull(1) ? null : reader.GetString(1)) is { } text)
                    {
                        data[definition.ConfigPath] = text;
                    }
                }
            }
            catch (SqliteException)
            {
                // The file exists but the schema does not yet (a database created by a previous start that
                // died before migrations, or this very process racing its own StartupInitializer). Falling
                // back to file/env configuration is right; the reload after PATCH /v1/config picks the rows up.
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
}

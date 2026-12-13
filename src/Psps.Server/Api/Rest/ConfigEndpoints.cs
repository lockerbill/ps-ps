using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Json;
using Psps.Core.Abstractions.Index;
using Psps.Core.Errors;
using Psps.Core.Options;
using Psps.Server.Hosting;

namespace Psps.Server.Api.Rest;

/// <summary><c>GET/PATCH /v1/config</c> (FS §13, §18; DS §12): the runtime-tunable settings, their effective
/// values and where each one currently comes from. A <c>PATCH</c> writes <c>settings</c> rows and reloads the
/// configuration root, so <c>IOptionsMonitor&lt;PspsOptions&gt;</c> — and therefore every service reading
/// <see cref="IPspsSettings"/> — sees the change without a restart.</summary>
public static class ConfigEndpoints
{
    public static IEndpointRouteBuilder MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        var group = app.MapGroup("/v1/config").WithTags("config");

        group.MapGet("/", GetAsync).RequireAuthorization(ScopePolicies.Admin).WithName("GetConfig");
        group.MapPatch("/", PatchAsync).RequireAuthorization(ScopePolicies.Admin).WithJsonBodySizeLimit().WithName("PatchConfig");

        return app;
    }

    private static async Task<IResult> GetAsync(
        IPspsSettings settings,
        ISettingsRepository settingsRepository,
        IConfiguration configuration,
        CancellationToken ct)
    {
        var overrides = await settingsRepository.GetAllAsync(ct).ConfigureAwait(false);
        return Results.Ok(Render(settings, overrides, configuration));
    }

    /// <summary>Validates every key and value first and writes nothing when any of them is bad (FS §15
    /// <c>Validation</c> with <c>details.problems</c>) — a half-applied config change would be worse than a
    /// rejected one. A key whose value is JSON <c>null</c> has its override removed and falls back to the
    /// file/environment/default value.</summary>
    private static async Task<IResult> PatchAsync(
        JsonObject? body,
        IPspsSettings settings,
        ISettingsRepository settingsRepository,
        ISettingsReloader reloader,
        IConfiguration configuration,
        CancellationToken ct)
    {
        if (body is null)
        {
            throw new ValidationException("a JSON object body is required.");
        }

        var problems = new List<string>();
        var writes = new List<(SettingDefinition Definition, JsonNode? Normalized)>();

        foreach (var (key, value) in body)
        {
            if (SettingsCatalog.Find(key) is not { } definition)
            {
                problems.Add($"{key}: unknown setting.");
                continue;
            }

            if (value is null)
            {
                writes.Add((definition, null));
                continue;
            }

            if (!definition.TryNormalize(value, out var normalized, out var problem))
            {
                problems.Add(problem!);
                continue;
            }

            writes.Add((definition, normalized));
        }

        if (problems.Count > 0)
        {
            throw new ValidationException($"{problems.Count} configuration problem(s): {string.Join("; ", problems)}")
            {
                Details = new Dictionary<string, object?>(StringComparer.Ordinal) { ["problems"] = problems },
            };
        }

        foreach (var (definition, normalized) in writes)
        {
            if (normalized is null)
            {
                await settingsRepository.DeleteAsync(definition.Key, ct).ConfigureAwait(false);
            }
            else
            {
                await settingsRepository.SetAsync(definition.Key, normalized.ToJsonString(), ct).ConfigureAwait(false);
            }
        }

        // Re-read the table into the configuration root; the change token this raises is what re-binds
        // PspsOptions, so `settings` below already reflects the write.
        reloader.Reload();

        var overrides = await settingsRepository.GetAllAsync(ct).ConfigureAwait(false);
        return Results.Ok(Render(settings, overrides, configuration));
    }

    private static Dictionary<string, ConfigEntryJson> Render(
        IPspsSettings settings,
        IReadOnlyDictionary<string, string> overrides,
        IConfiguration configuration)
    {
        var options = settings.Current;
        var result = new Dictionary<string, ConfigEntryJson>(SettingsCatalog.All.Count, StringComparer.Ordinal);

        foreach (var definition in SettingsCatalog.All)
        {
            var source = overrides.ContainsKey(definition.Key) ? "setting" : SourceOf(configuration, definition.ConfigPath);
            result[definition.Key] = new ConfigEntryJson(definition.Format(options), source);
        }

        return result;
    }

    /// <summary>Which configuration provider actually supplied a key, in the root's own precedence order
    /// (later providers win, so the search runs backwards). Only the two sources a user can point at are
    /// named — <c>appsettings.json</c> in the data directory and <c>PSPS_*</c> environment variables; a value
    /// coming from anywhere else (the command line, a host's own in-memory source, or nothing at all) reads as
    /// <c>default</c>, because there is no file or variable the user could go and edit.</summary>
    private static string SourceOf(IConfiguration configuration, string configPath)
    {
        if (configuration is not IConfigurationRoot root)
        {
            return "default";
        }

        var providers = root.Providers.ToList();
        for (var i = providers.Count - 1; i >= 0; i--)
        {
            var provider = providers[i];

            // The settings provider is handled by the caller (a row is "setting" whether or not it is the
            // winning provider), so it never answers here.
            if (provider is SettingsConfigurationProvider || !provider.TryGet(configPath, out _))
            {
                continue;
            }

            return provider switch
            {
                EnvironmentVariablesConfigurationProvider => "env",
                JsonConfigurationProvider => "file",
                _ => "default",
            };
        }

        return "default";
    }
}

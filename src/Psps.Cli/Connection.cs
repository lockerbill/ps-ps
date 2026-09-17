using System.CommandLine;
using Psps.Adapters.LocalFs;
using Psps.Adapters.S3;
using Psps.Client;
using Psps.Core.Abstractions.Storage;

namespace Psps.Cli;

/// <summary>The four global options (<c>--server</c>, <c>--key</c>, <c>--profile</c>, <c>--json</c>), added
/// once to the root command as <c>Recursive</c> so every subcommand inherits them, and threaded through to
/// every command family via <see cref="CliContext"/>.</summary>
public sealed record GlobalOptions(Option<string?> Server, Option<string?> Key, Option<string?> Profile, Option<bool> Json);

/// <summary>Bundles the CLI's environment and global options for one invocation, resolving the server
/// connection lazily — only commands that actually talk to the server (i.e. not <c>serve</c>, and not
/// <c>auth key create --data-dir</c>, which opens the index directly) ever need it.</summary>
public sealed class CliContext(CliEnvironment env, GlobalOptions globals)
{
    /// <summary>The adapters the CLI links (DS §11). Stateless and cheap to hold: a factory only builds
    /// adapters, and building one is what actually opens anything.</summary>
    private static readonly IStorageAdapterFactory[] LocalFactories = [new LocalFsAdapterFactory(), new S3AdapterFactory()];

    public CliEnvironment Env { get; } = env;

    public GlobalOptions Globals { get; } = globals;

    public bool IsJson(ParseResult parseResult) => parseResult.GetValue(Globals.Json);

    /// <summary>The adapter factory for a provider kind, for the one command that runs an adapter in this
    /// process rather than asking a server to: <c>psps index restore</c> exists precisely for the case where
    /// there is no server yet (FS §11, DS §11). Tests substitute the whole set through
    /// <see cref="CliEnvironment.AdapterFactories"/>.</summary>
    public IStorageAdapterFactory AdapterFactory(string providerKind)
    {
        ArgumentException.ThrowIfNullOrEmpty(providerKind);

        var factories = Env.AdapterFactories ?? LocalFactories;
        return factories.FirstOrDefault(f => string.Equals(f.ProviderKind, providerKind, StringComparison.Ordinal))
            ?? throw new CliUsageException($"no local adapter for provider '{providerKind}'.");
    }

    /// <summary>Resolves the connection (per <see cref="Connection.Resolve"/>) and builds a client via
    /// <see cref="CliEnvironment.HttpClientFactory"/>.</summary>
    public PspsClient CreateClient(ParseResult parseResult) => CreateClientForServer(parseResult).Client;

    /// <summary>The client plus the server URL it resolved to. <c>cp</c>/<c>sync</c> need the URL itself: a
    /// resume-state entry is only valid for the server whose session id it holds (DS §11).</summary>
    public (PspsClient Client, string Server) CreateClientForServer(ParseResult parseResult)
    {
        ArgumentNullException.ThrowIfNull(parseResult);

        var server = parseResult.GetValue(Globals.Server);
        var key = parseResult.GetValue(Globals.Key);
        var profile = parseResult.GetValue(Globals.Profile);
        var (resolvedServer, resolvedKey) = Connection.Resolve(Env, server, key, profile);
        return (new PspsClient(Env.HttpClientFactory(resolvedServer, resolvedKey)), resolvedServer);
    }
}

/// <summary>Resolves the server/key pair a command should talk to (contracts.md "CLI shapes"): explicit
/// <c>--server</c>/<c>--key</c> options, then <c>PSPS_SERVER</c>/<c>PSPS_API_KEY</c>, then the active profile
/// (<c>--profile &lt;name&gt;</c> overrides the file's <c>current</c>) — each field resolved independently, so
/// e.g. <c>--key</c> can come from the command line while <c>--server</c> falls back to a profile.</summary>
public static class Connection
{
    public static (string Server, string? Key) Resolve(CliEnvironment env, string? serverOption, string? keyOption, string? profileOption)
    {
        ArgumentNullException.ThrowIfNull(env);

        var server = serverOption;
        var key = keyOption;

        if (server is null && GetEnvironmentVariable(env, "PSPS_SERVER") is { Length: > 0 } envServer)
        {
            server = envServer;
        }

        if (key is null && GetEnvironmentVariable(env, "PSPS_API_KEY") is { Length: > 0 } envKey)
        {
            key = envKey;
        }

        if (server is null || key is null)
        {
            var profiles = Psps.Cli.Profiles.Load(env.ProfilesPath);
            var name = profileOption ?? profiles.Current;
            if (name is not null && profiles.Profiles.TryGetValue(name, out var entry))
            {
                server ??= entry.Server;
                key ??= entry.Key;
            }
        }

        if (string.IsNullOrEmpty(server))
        {
            throw new CliUsageException(
                "no server configured. Use --server, set PSPS_SERVER, or run 'psps profile set-server <url>' then 'psps profile use <name>'.");
        }

        return (server, key);
    }

    private static string? GetEnvironmentVariable(CliEnvironment env, string name) =>
        env.EnvironmentVariables.TryGetValue(name, out var value) ? value : null;
}

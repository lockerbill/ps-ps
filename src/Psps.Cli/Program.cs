using System.Collections;
using System.CommandLine;
using Psps.Cli.Commands;
using Psps.Client;
using Psps.Core.Errors;

namespace Psps.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var envVars = Environment.GetEnvironmentVariables()
            .Cast<DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.OrdinalIgnoreCase);

        var env = new CliEnvironment(
            Console.Out,
            Console.Error,
            PspsClient.CreateHttpClient,
            Profiles.DefaultPath(),
            ResumeState.DefaultPath(),
            envVars,
            !Console.IsErrorRedirected,
            Console.OpenStandardOutput,
            Console.In);

        return await RunAsync(args, env).ConfigureAwait(false);
    }

    public static async Task<int> RunAsync(string[] args, CliEnvironment env, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(env);

        var root = new RootCommand("ps-ps - Personal Storage Proxy Server");

        var serverOption = new Option<string?>("--server") { Description = "Server URL (env PSPS_SERVER).", Recursive = true };
        var keyOption = new Option<string?>("--key") { Description = "API key (env PSPS_API_KEY).", Recursive = true };
        var profileOption = new Option<string?>("--profile") { Description = "Named connection profile to use.", Recursive = true };
        var jsonOption = new Option<bool>("--json") { Description = "Machine-readable JSON output.", Recursive = true };

        root.Options.Add(serverOption);
        root.Options.Add(keyOption);
        root.Options.Add(profileOption);
        root.Options.Add(jsonOption);

        var globals = new GlobalOptions(serverOption, keyOption, profileOption, jsonOption);
        var ctx = new CliContext(env, globals);

        root.Subcommands.Add(ServeCommand.Build(ctx));
        root.Subcommands.Add(StatusCommand.Build(ctx));
        root.Subcommands.Add(LsCommand.Build(ctx));
        root.Subcommands.Add(StatCommand.Build(ctx));
        root.Subcommands.Add(CatCommand.Build(ctx));
        root.Subcommands.Add(MkdirCommand.Build(ctx));
        root.Subcommands.Add(MvCommand.Build(ctx));
        root.Subcommands.Add(RmCommand.Build(ctx));
        root.Subcommands.Add(CpCommand.Build(ctx));
        root.Subcommands.Add(SyncCommand.Build(ctx));
        root.Subcommands.Add(PartitionCommands.Build(ctx));
        root.Subcommands.Add(ProfileCommands.Build(ctx));
        root.Subcommands.Add(AuthCommands.Build(ctx));
        root.Subcommands.Add(RulesCommands.Build(ctx));
        root.Subcommands.Add(ConfigCommands.Build(ctx));
        root.Subcommands.Add(JobsCommands.Build(ctx));
        root.Subcommands.Add(TrashCommands.Build(ctx));
        root.Subcommands.Add(ShareCommands.Build(ctx));
        root.Subcommands.Add(MigrateCommand.Build(ctx));
        root.Subcommands.Add(RebalanceCommands.Build(ctx));
        root.Subcommands.Add(ScrubCommand.Build(ctx));
        root.Subcommands.Add(IntegrityCommands.Build(ctx));
        root.Subcommands.Add(IndexCommands.Build(ctx));

        var parseResult = root.Parse(args);

        // System.CommandLine's own parse-error handling would exit 1; contracts.md wants 2 for usage errors,
        // so parse errors are reported and short-circuited here instead of letting InvokeAsync's default
        // ParseErrorAction run.
        if (parseResult.Errors.Count > 0)
        {
            foreach (var error in parseResult.Errors)
            {
                await env.Err.WriteLineAsync(error.Message).ConfigureAwait(false);
            }

            return ExitCodes.Usage;
        }

        var invocationConfig = new InvocationConfiguration
        {
            Output = env.Out,
            Error = env.Err,
            EnableDefaultExceptionHandler = false,
        };

        try
        {
            return await parseResult.InvokeAsync(invocationConfig, ct).ConfigureAwait(false);
        }
        catch (PspsApiException ex)
        {
            await env.Err.WriteLineAsync($"error: {ex.Message} ({ex.Code}, request {ex.RequestId})").ConfigureAwait(false);
            return ExitCodes.From(ex);
        }
        catch (CliUsageException ex)
        {
            await env.Err.WriteLineAsync($"error: {ex.Message}").ConfigureAwait(false);
            return ExitCodes.Usage;
        }
        catch (HttpRequestException ex)
        {
            await env.Err.WriteLineAsync($"error: could not reach the server: {ex.Message}").ConfigureAwait(false);
            return ExitCodes.ProviderError;
        }
        catch (PspsException ex)
        {
            // A Core exception raised client-side (e.g. VirtualPath.Parse on a malformed remote path) before
            // any request was even made — never went through the server's FS §15 mapping, so it is treated as
            // a usage error rather than looked up in ExitCodes.From.
            await env.Err.WriteLineAsync($"error: {ex.Message} ({ex.Code})").ConfigureAwait(false);
            return ExitCodes.Usage;
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C or a caller-supplied CancellationToken firing mid-command (e.g. a large cp) — not a
            // failure of the command itself, so it gets its own plain message rather than "error: ...".
            await env.Err.WriteLineAsync("interrupted").ConfigureAwait(false);
            return ExitCodes.Generic;
        }
        catch (Exception ex)
        {
            await env.Err.WriteLineAsync($"error: {ex.Message}").ConfigureAwait(false);
            return ExitCodes.Generic;
        }
    }
}

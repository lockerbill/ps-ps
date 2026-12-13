using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary><c>psps config get|set</c> (FS §17, §18): the *server's* runtime-tunable settings, over
/// <c>GET/PATCH /v1/config</c>. Not to be confused with the client-side connection settings, which live in
/// profiles (<c>psps profile</c>).</summary>
public static class ConfigCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("config", "Read and change the server's runtime settings.");
        root.Subcommands.Add(BuildGet(ctx));
        root.Subcommands.Add(BuildSet(ctx));
        return root;
    }

    private static Command BuildGet(CliContext ctx)
    {
        var cmd = new Command("get", "Show the runtime settings and where each value comes from.");
        var keyArg = new Argument<string?>("key") { Description = "One setting, e.g. trash.retention. Omit for all.", Arity = ArgumentArity.ZeroOrOne };
        cmd.Arguments.Add(keyArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var config = await client.GetConfigAsync(ct).ConfigureAwait(false);
            var key = parseResult.GetValue(keyArg);

            if (key is not null && !config.ContainsKey(key))
            {
                throw new CliUsageException($"unknown setting '{key}'.");
            }

            var entries = key is null
                ? config
                : new Dictionary<string, ConfigEntryModel>(StringComparer.Ordinal) { [key] = config[key] };

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, entries);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"KEY",-38} {"VALUE",-24} SOURCE");
            foreach (var (name, entry) in entries)
            {
                ctx.Env.Out.WriteLine($"{name,-38} {FormatValue(entry.Value),-24} {entry.Source}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildSet(CliContext ctx)
    {
        var cmd = new Command("set", "Change one runtime setting (or remove the override with --unset).");
        var keyArg = new Argument<string>("key");
        var valueArg = new Argument<string?>("value") { Arity = ArgumentArity.ZeroOrOne };
        var unsetOpt = new Option<bool>("--unset") { Description = "Remove the stored override so the file/environment/default value applies again." };
        cmd.Arguments.Add(keyArg);
        cmd.Arguments.Add(valueArg);
        cmd.Options.Add(unsetOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var key = parseResult.GetValue(keyArg)!;
            var value = parseResult.GetValue(valueArg);
            var unset = parseResult.GetValue(unsetOpt);

            if (unset && value is not null)
            {
                throw new CliUsageException("--unset takes no value.");
            }

            if (!unset && value is null)
            {
                throw new CliUsageException("a value is required (or pass --unset).");
            }

            // Always sent as a JSON string: the CLI has no type table, and the server accepts a string form
            // for every setting precisely so this can stay type-blind (SettingsCatalog).
            var body = new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                [key] = unset ? null : JsonValue.Create(value),
            };

            var client = ctx.CreateClient(parseResult);
            var config = await client.PatchConfigAsync(body, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, config);
                return ExitCodes.Ok;
            }

            var entry = config[key];
            ctx.Env.Out.WriteLine($"{key} = {FormatValue(entry.Value)} ({entry.Source})");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary>A JSON string prints as its text (so a duration is <c>7.00:00:00</c>, not <c>"7.00:00:00"</c>);
    /// every other kind prints as it appears on the wire.</summary>
    private static string FormatValue(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.GetRawText();
}

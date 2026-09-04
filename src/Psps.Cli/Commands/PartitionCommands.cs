using System.CommandLine;
using System.Globalization;
using System.Text.Json.Nodes;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary><c>psps partition add localfs|list|show|remove</c> (FS §17). M1 ships only the LocalFs adapter
/// (CLAUDE.md hard constraints), so <c>add</c> has a single provider subcommand.</summary>
public static class PartitionCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("partition", "Manage storage partitions.");

        var add = new Command("add", "Add a partition.");
        add.Subcommands.Add(BuildAddLocalFs(ctx));
        root.Subcommands.Add(add);

        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildShow(ctx));
        root.Subcommands.Add(BuildRemove(ctx));

        return root;
    }

    private static Command BuildAddLocalFs(CliContext ctx)
    {
        var cmd = new Command("localfs", "Add a LocalFs partition.");
        var nameOpt = new Option<string>("--name") { Description = "Partition name.", Required = true };
        var pathOpt = new Option<string>("--path") { Description = "Directory on the server's filesystem.", Required = true };
        var capacityOpt = new Option<string?>("--capacity") { Description = "Reported capacity: bytes, or an IEC size like 10GiB." };
        cmd.Options.Add(nameOpt);
        cmd.Options.Add(pathOpt);
        cmd.Options.Add(capacityOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var config = new JsonObject { ["path"] = parseResult.GetValue(pathOpt) };
            var capacityText = parseResult.GetValue(capacityOpt);
            if (capacityText is not null)
            {
                config["capacityBytes"] = ParseCapacity(capacityText);
            }

            var create = new PartitionCreateModel(parseResult.GetValue(nameOpt)!, "localfs", null, config, null, null);
            var client = ctx.CreateClient(parseResult);
            var partition = await client.AddPartitionAsync(create, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, partition);
            }
            else
            {
                ctx.Env.Out.WriteLine($"added partition '{partition.Name}' ({partition.Id}).");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List partitions.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var partitions = await client.ListPartitionsAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, partitions);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"NAME",-20} {"PROVIDER",-10} {"STATE",-10} {"USED",14} {"CAPACITY",14}");
            foreach (var p in partitions)
            {
                ctx.Env.Out.WriteLine($"{p.Name,-20} {p.Provider,-10} {p.State,-10} {p.UsedBytes,14} {Output.FormatOptionalSize(p.CapacityBytes),14}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildShow(CliContext ctx)
    {
        var cmd = new Command("show", "Show one partition.");
        var idArg = new Argument<string>("idOrName");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var p = await client.GetPartitionAsync(parseResult.GetValue(idArg)!, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, p);
                return ExitCodes.Ok;
            }

            var w = ctx.Env.Out;
            w.WriteLine($"id: {p.Id}");
            w.WriteLine($"name: {p.Name}");
            w.WriteLine($"provider: {p.Provider}");
            w.WriteLine($"root: {p.Root}");
            w.WriteLine($"state: {p.State}");
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"capacity: {Output.FormatOptionalSize(p.CapacityBytes)}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"used: {p.UsedBytes}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"reserved: {p.ReservedBytes}"));
            w.WriteLine($"priority: {p.Priority.ToString(CultureInfo.InvariantCulture)}");
            w.WriteLine($"tags: {string.Join(',', p.Tags)}");
            w.WriteLine($"config: {p.Config.ToJsonString()}");
            w.WriteLine($"health: {(p.Health.Ok ? "ok" : "error: " + p.Health.Error)}");
            w.WriteLine($"drained: {(p.Drained ? "true" : "false")}");
            w.WriteLine($"createdAt: {p.CreatedAt:O}");
            w.WriteLine($"updatedAt: {p.UpdatedAt:O}");

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildRemove(CliContext ctx)
    {
        var cmd = new Command("remove", "Remove a partition.");
        var idArg = new Argument<string>("idOrName");
        var forceOpt = new Option<bool>("--force") { Description = "Remove even if the partition still holds blobs (nodes are marked missing)." };
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(forceOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var idOrName = parseResult.GetValue(idArg)!;
            await client.RemovePartitionAsync(idOrName, parseResult.GetValue(forceOpt), ct).ConfigureAwait(false);
            ctx.Env.Out.WriteLine($"removed partition '{idOrName}'.");

            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary>Bytes, or an IEC size like <c>10GiB</c>/<c>512MiB</c> (case-insensitive).</summary>
    private static long ParseCapacity(string text)
    {
        var trimmed = text.Trim();
        ReadOnlySpan<(string Suffix, long Mult)> units =
        [
            ("TiB", 1L << 40),
            ("GiB", 1L << 30),
            ("MiB", 1L << 20),
            ("KiB", 1L << 10),
            ("B", 1L),
        ];

        foreach (var (suffix, mult) in units)
        {
            if (trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var numberPart = trimmed[..^suffix.Length].Trim();
                if (double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                {
                    return (long)(number * mult);
                }

                throw new CliUsageException($"invalid capacity '{text}'.");
            }
        }

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plainBytes))
        {
            return plainBytes;
        }

        throw new CliUsageException($"invalid capacity '{text}' (expected bytes or an IEC size like 10GiB).");
    }
}

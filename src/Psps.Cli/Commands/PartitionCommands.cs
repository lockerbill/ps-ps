using System.CommandLine;
using System.Globalization;
using System.Text.Json.Nodes;
using Psps.Client;
using Psps.Core.Placement;
using Psps.Core.Services;

namespace Psps.Cli.Commands;

/// <summary><c>psps partition add localfs|s3|list|show|set-state|tag|set|health|remove</c> (FS §17, §4).
/// <c>add</c> has one subcommand per provider that ships; the OAuth providers (Drive, OneDrive, Dropbox) and
/// <c>drain</c>, <c>rescan</c> and <c>reauth</c> arrive with the milestones that implement them.</summary>
public static class PartitionCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("partition", "Manage storage partitions.");

        var add = new Command("add", "Add a partition.");
        add.Subcommands.Add(BuildAddLocalFs(ctx));
        add.Subcommands.Add(BuildAddS3(ctx));
        root.Subcommands.Add(add);

        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildShow(ctx));
        root.Subcommands.Add(BuildSetState(ctx));
        root.Subcommands.Add(BuildTag(ctx));
        root.Subcommands.Add(BuildSet(ctx));
        root.Subcommands.Add(BuildHealth(ctx));
        root.Subcommands.Add(BuildRemove(ctx));

        return root;
    }

    private static Command BuildSetState(CliContext ctx)
    {
        var cmd = new Command("set-state", "Set a partition's state (FS 4.2).");
        var idArg = new Argument<string>("idOrName");
        var stateArg = new Argument<string>("state") { Description = "active | readonly | disabled." };
        cmd.Arguments.Add(idArg);
        cmd.Arguments.Add(stateArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var state = parseResult.GetValue(stateArg)!.ToLowerInvariant();

            // 'draining' needs the M8 migrate job and 'unreachable' is only ever set by health checks, so
            // neither is offered here; the server refuses them too.
            if (state is not ("active" or "readonly" or "disabled"))
            {
                throw new CliUsageException($"invalid state '{state}' (expected active, readonly or disabled).");
            }

            var client = ctx.CreateClient(parseResult);
            var partition = await client
                .PatchPartitionAsync(parseResult.GetValue(idArg)!, new PartitionPatchModel(State: state), ct)
                .ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"partition '{partition.Name}' is now {partition.State}.");
        });

        return cmd;
    }

    private static Command BuildTag(CliContext ctx)
    {
        var cmd = new Command("tag", "Add or remove placement tags on a partition.");
        var idArg = new Argument<string>("idOrName");
        var addOpt = new Option<string[]>("--add") { Description = "Tag to add (repeatable).", Arity = ArgumentArity.ZeroOrMore };
        var removeOpt = new Option<string[]>("--remove") { Description = "Tag to remove (repeatable).", Arity = ArgumentArity.ZeroOrMore };
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(addOpt);
        cmd.Options.Add(removeOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var add = parseResult.GetValue(addOpt) ?? [];
            var remove = parseResult.GetValue(removeOpt) ?? [];
            if (add.Length == 0 && remove.Length == 0)
            {
                throw new CliUsageException("pass at least one --add or --remove.");
            }

            var idOrName = parseResult.GetValue(idArg)!;
            var client = ctx.CreateClient(parseResult);

            // PATCH replaces the whole tag list, so the new one is computed from what the server currently
            // holds. Two concurrent `partition tag` runs can therefore lose each other's edit — acceptable for
            // a single-user CLI, and the alternative (an add/remove API) is not in FS §13.
            var current = await client.GetPartitionAsync(idOrName, ct).ConfigureAwait(false);
            var tags = new List<string>(current.Tags);
            tags.RemoveAll(t => remove.Contains(t, StringComparer.Ordinal));
            foreach (var tag in add.Where(t => !tags.Contains(t, StringComparer.Ordinal)))
            {
                tags.Add(tag);
            }

            var partition = await client
                .PatchPartitionAsync(idOrName, new PartitionPatchModel(Tags: tags), ct)
                .ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"tags: {string.Join(',', partition.Tags)}");
        });

        return cmd;
    }

    private static Command BuildSet(CliContext ctx)
    {
        var cmd = new Command("set", "Change a partition's placement knobs.");
        var idArg = new Argument<string>("idOrName");
        var priorityOpt = new Option<int?>("--priority") { Description = "Placement tie-breaker; higher wins." };
        var headroomBytesOpt = new Option<string?>("--headroom-bytes") { Description = "Space to keep free: bytes or an IEC size like 512MiB." };
        var headroomPercentOpt = new Option<double?>("--headroom-percent") { Description = "Space to keep free, as a percentage of capacity (0-50)." };
        var capacityOpt = new Option<string?>("--capacity") { Description = "Override the reported capacity (IEC size), or 'none' to clear the override." };
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(priorityOpt);
        cmd.Options.Add(headroomBytesOpt);
        cmd.Options.Add(headroomPercentOpt);
        cmd.Options.Add(capacityOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var capacityText = parseResult.GetValue(capacityOpt);
            var headroomText = parseResult.GetValue(headroomBytesOpt);

            var capacity = capacityText switch
            {
                null => Optional<long?>.None,
                var text when string.Equals(text, "none", StringComparison.OrdinalIgnoreCase) => Optional<long?>.Some(null),
                var text => Optional<long?>.Some(ParseCapacity(text)),
            };

            var patch = new PartitionPatchModel(
                Priority: parseResult.GetValue(priorityOpt),
                HeadroomBytes: headroomText is null ? null : ParseCapacity(headroomText),
                HeadroomPercent: parseResult.GetValue(headroomPercentOpt),
                CapacityOverrideBytes: capacity);

            if (patch is { Priority: null, HeadroomBytes: null, HeadroomPercent: null } && !capacity.HasValue)
            {
                throw new CliUsageException("pass at least one of --priority, --headroom-bytes, --headroom-percent or --capacity.");
            }

            var client = ctx.CreateClient(parseResult);
            var partition = await client.PatchPartitionAsync(parseResult.GetValue(idArg)!, patch, ct).ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"updated partition '{partition.Name}'.");
        });

        return cmd;
    }

    private static Command BuildHealth(CliContext ctx)
    {
        var cmd = new Command("health", "Run a health check on a partition now.");
        var idArg = new Argument<string>("idOrName");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var partition = await client.CheckPartitionHealthAsync(parseResult.GetValue(idArg)!, ct).ConfigureAwait(false);
            var summary = partition.Health.Ok ? "ok" : "error: " + partition.Health.Error;

            return WriteResult(ctx, parseResult, partition, $"health: {summary}");
        });

        return cmd;
    }

    /// <summary>JSON output is the whole partition; human output is the one line the caller cares about.</summary>
    private static int WriteResult(CliContext ctx, System.CommandLine.ParseResult parseResult, PartitionModel partition, string line)
    {
        if (ctx.IsJson(parseResult))
        {
            Output.WriteJson(ctx.Env.Out, partition);
        }
        else
        {
            ctx.Env.Out.WriteLine(line);
        }

        return ExitCodes.Ok;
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

    /// <summary><c>psps partition add s3</c> (FS §17): any S3-compatible bucket — AWS, Cloudflare R2,
    /// Backblaze B2, MinIO. <c>--capacity</c> is required because a bucket reports no quota of its own
    /// (DS §7.2), and the secret may arrive in <c>PSPS_S3_SECRET_KEY</c> instead of on the command line so it
    /// never lands in shell history. Neither key is ever echoed: the server redacts both on the way back
    /// out.</summary>
    private static Command BuildAddS3(CliContext ctx)
    {
        var cmd = new Command("s3", "Add an S3-compatible partition (AWS S3, Cloudflare R2, Backblaze B2, MinIO, ...).");
        var nameOpt = new Option<string>("--name") { Description = "Partition name.", Required = true };
        var endpointOpt = new Option<string>("--endpoint") { Description = "Bucket endpoint URL, e.g. https://s3.eu-central-1.amazonaws.com.", Required = true };
        var bucketOpt = new Option<string>("--bucket") { Description = "Bucket name.", Required = true };
        var accessKeyOpt = new Option<string>("--access-key") { Description = "Access key id.", Required = true };
        var secretKeyOpt = new Option<string?>("--secret-key") { Description = "Secret access key; defaults to the PSPS_S3_SECRET_KEY environment variable." };
        var capacityOpt = new Option<string>("--capacity") { Description = "Reported capacity: bytes, or an IEC size like 10GiB. Required — buckets report no quota.", Required = true };
        var regionOpt = new Option<string?>("--region") { Description = "Signing region (default us-east-1; Cloudflare R2 uses 'auto')." };
        var pathStyleOpt = new Option<bool?>("--path-style") { Description = "Path-style addressing (default true; AWS S3 wants false)." };
        var storageClassOpt = new Option<string?>("--storage-class") { Description = "Storage class for new objects, e.g. STANDARD." };
        var priorityOpt = new Option<int?>("--priority") { Description = "Placement tie-breaker; higher wins." };
        var tagOpt = new Option<string[]>("--tag") { Description = "Placement tag (repeatable).", Arity = ArgumentArity.ZeroOrMore };

        cmd.Options.Add(nameOpt);
        cmd.Options.Add(endpointOpt);
        cmd.Options.Add(bucketOpt);
        cmd.Options.Add(accessKeyOpt);
        cmd.Options.Add(secretKeyOpt);
        cmd.Options.Add(capacityOpt);
        cmd.Options.Add(regionOpt);
        cmd.Options.Add(pathStyleOpt);
        cmd.Options.Add(storageClassOpt);
        cmd.Options.Add(priorityOpt);
        cmd.Options.Add(tagOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var secretKey = parseResult.GetValue(secretKeyOpt);
            if (string.IsNullOrEmpty(secretKey)
                && ctx.Env.EnvironmentVariables.TryGetValue("PSPS_S3_SECRET_KEY", out var fromEnv)
                && !string.IsNullOrEmpty(fromEnv))
            {
                secretKey = fromEnv;
            }

            if (string.IsNullOrEmpty(secretKey))
            {
                throw new CliUsageException("--secret-key or PSPS_S3_SECRET_KEY is required.");
            }

            var config = new JsonObject
            {
                ["endpoint"] = parseResult.GetValue(endpointOpt),
                ["bucket"] = parseResult.GetValue(bucketOpt),
                ["accessKeyId"] = parseResult.GetValue(accessKeyOpt),
                ["secretAccessKey"] = secretKey,
                ["capacityBytes"] = ParseCapacity(parseResult.GetValue(capacityOpt)!),
                ["forcePathStyle"] = parseResult.GetValue(pathStyleOpt) ?? true,
            };

            if (parseResult.GetValue(regionOpt) is { Length: > 0 } region)
            {
                config["region"] = region;
            }

            if (parseResult.GetValue(storageClassOpt) is { Length: > 0 } storageClass)
            {
                config["storageClass"] = storageClass;
            }

            var tags = parseResult.GetValue(tagOpt) ?? [];
            var create = new PartitionCreateModel(
                parseResult.GetValue(nameOpt)!,
                "s3",
                null,
                config,
                tags.Length == 0 ? null : tags,
                parseResult.GetValue(priorityOpt));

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
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"capacityOverride: {Output.FormatOptionalSize(p.CapacityOverrideBytes)}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"capacityShrunk: {Output.FormatOptionalSize(p.CapacityShrunkBytes)}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"used: {p.UsedBytes}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"reserved: {p.ReservedBytes}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"headroomBytes: {p.HeadroomBytes}"));
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"headroomPercent: {p.HeadroomPercent}"));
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

    /// <summary>Bytes, or an IEC size like <c>10GiB</c>/<c>512MiB</c> (case-insensitive); shared with the rules
    /// CLI (M2 task 4) via <see cref="ByteSize.TryParse"/>.</summary>
    private static long ParseCapacity(string text)
    {
        if (ByteSize.TryParse(text, out var bytes))
        {
            return bytes;
        }

        throw new CliUsageException($"invalid capacity '{text}' (expected bytes or an IEC size like 10GiB).");
    }
}

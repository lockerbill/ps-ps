using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Cli.OAuth;
using Psps.Client;
using Psps.Core.Placement;
using Psps.Core.Services;

namespace Psps.Cli.Commands;

/// <summary><c>psps partition add localfs|s3|gdrive|list|show|set-state|drain|rescan|tag|set|health|reauth|remove</c>
/// (FS §17, §4). <c>add</c> has one subcommand per provider that ships; OneDrive and Dropbox arrive with the
/// milestones that implement them.</summary>
public static class PartitionCommands
{
    private const string Gdrive = "gdrive";
    private const string Onedrive = "onedrive";
    private const string Dropbox = "dropbox";

    /// <summary>Short enough that a small drain or rescan feels synchronous, long enough not to hammer the
    /// server on a partition that takes hours — the same interval <c>psps migrate</c> uses.</summary>
    private static readonly TimeSpan JobPollInterval = TimeSpan.FromMilliseconds(200);

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("partition", "Manage storage partitions.");

        var add = new Command("add", "Add a partition.");
        add.Subcommands.Add(BuildAddLocalFs(ctx));
        add.Subcommands.Add(BuildAddS3(ctx));
        add.Subcommands.Add(BuildAddGdrive(ctx));
        add.Subcommands.Add(BuildAddOnedrive(ctx));
        add.Subcommands.Add(BuildAddDropbox(ctx));
        root.Subcommands.Add(add);

        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildShow(ctx));
        root.Subcommands.Add(BuildSetState(ctx));
        root.Subcommands.Add(BuildDrain(ctx));
        root.Subcommands.Add(BuildRescan(ctx));
        root.Subcommands.Add(BuildTag(ctx));
        root.Subcommands.Add(BuildSet(ctx));
        root.Subcommands.Add(BuildHealth(ctx));
        root.Subcommands.Add(BuildReauth(ctx));
        root.Subcommands.Add(BuildRemove(ctx));

        return root;
    }

    private static Command BuildSetState(CliContext ctx)
    {
        var cmd = new Command("set-state", "Set a partition's state (FS 4.2).");
        var idArg = new Argument<string>("idOrName");
        var stateArg = new Argument<string>("state") { Description = "active | readonly | draining | disabled." };
        cmd.Arguments.Add(idArg);
        cmd.Arguments.Add(stateArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var state = parseResult.GetValue(stateArg)!.ToLowerInvariant();

            // 'unreachable' is only ever set by health checks, so it is not offered here; the server refuses
            // it too (FS §4.2).
            if (state is not ("active" or "readonly" or "draining" or "disabled"))
            {
                throw new CliUsageException($"invalid state '{state}' (expected active, readonly, draining or disabled).");
            }

            var client = ctx.CreateClient(parseResult);
            var idOrName = parseResult.GetValue(idArg)!;

            // Setting 'draining' STARTS a job (FS §9), so this spelling of it reports which one — otherwise
            // nothing would tell the user that the PATCH set thousands of blobs moving.
            if (string.Equals(state, "draining", StringComparison.Ordinal))
            {
                var (draining, jobId) = await client.DrainPartitionAsync(idOrName, ct).ConfigureAwait(false);
                return WriteResult(
                    ctx,
                    parseResult,
                    draining,
                    $"partition '{draining.Name}' is now {draining.State}" + (jobId is null ? "." : $" (job {jobId})."));
            }

            var partition = await client
                .PatchPartitionAsync(idOrName, new PartitionPatchModel(State: state), ct)
                .ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"partition '{partition.Name}' is now {partition.State}.");
        });

        return cmd;
    }

    /// <summary><c>psps partition drain &lt;name|id&gt;</c> (FS §4.2, §9, §17): the same PATCH as
    /// <c>set-state draining</c>, but written as what it is — an operation that takes time. It waits for the
    /// drain job by default and reports what moved; <c>--no-wait</c> prints the job id for
    /// <c>psps jobs watch</c>.</summary>
    private static Command BuildDrain(CliContext ctx)
    {
        var cmd = new Command("drain", "Migrate every blob off a partition so it can be removed.");
        var idArg = new Argument<string>("idOrName");
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var idOrName = parseResult.GetValue(idArg)!;
            var json = ctx.IsJson(parseResult);

            var client = ctx.CreateClient(parseResult);
            var (partition, jobId) = await client.DrainPartitionAsync(idOrName, ct).ConfigureAwait(false);

            if (jobId is null)
            {
                throw new CliUsageException($"the server set '{partition.Name}' to draining but did not say which job it started.");
            }

            if (parseResult.GetValue(noWaitOpt))
            {
                if (json)
                {
                    // The JOB, not the partition: --json output is what a script follows, and `psps jobs
                    // watch` is what it follows it with (the same shape `psps migrate --no-wait` prints).
                    Output.WriteJson(ctx.Env.Out, await client.GetJobAsync(jobId, ct).ConfigureAwait(false));
                }
                else
                {
                    ctx.Env.Out.WriteLine($"job {jobId}");
                }

                return ExitCodes.Ok;
            }

            var terminal = await client.WatchJobAsync(jobId, JobPollInterval, null, ct).ConfigureAwait(false);

            if (json)
            {
                Output.WriteJson(ctx.Env.Out, terminal);
            }
            else if (terminal.Status == "succeeded")
            {
                var (migrated, bytes) = DrainTotals(terminal.Result);
                ctx.Env.Out.WriteLine($"drained {partition.Name} ({migrated} blobs, {bytes} bytes)");
            }
            else
            {
                ctx.Env.Err.WriteLine(
                    $"error: job {terminal.Id} {terminal.Status}{(string.IsNullOrEmpty(terminal.Error) ? "" : ": " + terminal.Error)}");
            }

            return terminal.Status == "succeeded" ? ExitCodes.Ok : ExitCodes.Generic;
        });

        return cmd;
    }

    /// <summary>The counts the drain reported, or <c>?</c> for a server that reported nothing. Never numbers
    /// the client made up: only the server knows what actually moved.</summary>
    private static (string Migrated, string Bytes) DrainTotals(JsonElement? result) =>
        (ReportedNumber(result, "migrated"), ReportedNumber(result, "bytes"));

    private static string ReportedNumber(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty(name, out var value)
        && value.TryGetInt64(out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : "?";

    /// <summary><c>psps partition rescan &lt;name|id&gt; [--adopt-missing-as-deleted]</c> (FS §4.4, §11,
    /// §17): reconciles one partition's provider tree with the index. It waits for the job by default and
    /// prints the counts the SERVER reported; <c>--no-wait</c> prints the job id for <c>psps jobs watch</c>.</summary>
    private static Command BuildRescan(CliContext ctx)
    {
        var cmd = new Command("rescan", "Reconcile a partition's provider tree with the index.");
        var idArg = new Argument<string>("idOrName");
        var adoptOpt = new Option<bool>("--adopt-missing-as-deleted")
        {
            Description = "Hide files whose objects have vanished, instead of only flagging them.",
        };
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(adoptOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var json = ctx.IsJson(parseResult);
            var client = ctx.CreateClient(parseResult);
            var job = await client
                .RescanPartitionAsync(parseResult.GetValue(idArg)!, parseResult.GetValue(adoptOpt), ct)
                .ConfigureAwait(false);

            if (parseResult.GetValue(noWaitOpt))
            {
                if (json)
                {
                    Output.WriteJson(ctx.Env.Out, job);
                }
                else
                {
                    ctx.Env.Out.WriteLine($"job {job.Id}");
                }

                return ExitCodes.Ok;
            }

            var terminal = await client.WatchJobAsync(job.Id, JobPollInterval, null, ct).ConfigureAwait(false);

            if (json)
            {
                Output.WriteJson(ctx.Env.Out, terminal);
            }
            else if (terminal.Status == "succeeded")
            {
                ctx.Env.Out.WriteLine(RescanLine(terminal.Result));
            }
            else
            {
                ctx.Env.Err.WriteLine(
                    $"error: job {terminal.Id} {terminal.Status}{(string.IsNullOrEmpty(terminal.Error) ? "" : ": " + terminal.Error)}");
            }

            return terminal.Status == "succeeded" ? ExitCodes.Ok : ExitCodes.Generic;
        });

        return cmd;
    }

    /// <summary>One rescan report as one line, in the order FS §11 introduces the cases. Shared with
    /// <c>psps index rescan|rebuild</c>, which prints the same line per partition. Every figure is the
    /// server's; a server that reported nothing prints <c>?</c> rather than a zero this end invented.</summary>
    internal static string RescanLine(JsonElement? result) =>
        $"imported {ReportedNumber(result, "imported")}, " +
        $"missing {ReportedNumber(result, "missing")}, " +
        $"mismatched {ReportedNumber(result, "mismatched")}, " +
        $"conflicts {ReportedNumber(result, "conflicts")}, " +
        $"stale temporaries {ReportedNumber(result, "staleTemporaries")}, " +
        $"trash rebuilt {ReportedNumber(result, "trashRebuilt")}";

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

    /// <summary><c>psps partition add gdrive</c> (FS §17, §4.2; DS §7.3). The CLI opens a loopback listener,
    /// asks the SERVER for a consent URL, sends the user to it and relays the authorisation code back: the
    /// OAuth client secret never leaves the server and the CLI never handles a refresh token (ADR-0020).
    /// <c>--client-secret</c> may arrive in <c>PSPS_GDRIVE_CLIENT_SECRET</c> instead, so it stays out of
    /// shell history; with neither, the server falls back to <c>providers.gdrive.clientId/clientSecret</c>.
    ///
    /// <para>The grant asks for the full Drive scope, not <c>drive.file</c>: rescan has to see content that
    /// other tools put in the folder, and <c>drive.file</c> would only ever show what ps-ps created.</para></summary>
    private static Command BuildAddGdrive(CliContext ctx)
    {
        var cmd = new Command(Gdrive, "Add a Google Drive partition (authorises in a browser).");
        var nameOpt = new Option<string>("--name") { Description = "Partition name.", Required = true };
        var rootOpt = new Option<string?>("--root") { Description = "Folder inside the account (default 'ps-ps')." };
        var clientIdOpt = new Option<string?>("--client-id") { Description = "OAuth client id; defaults to the server's providers.gdrive.clientId." };
        var clientSecretOpt = new Option<string?>("--client-secret") { Description = "OAuth client secret; defaults to the PSPS_GDRIVE_CLIENT_SECRET environment variable, then to the server's providers.gdrive.clientSecret." };
        var noBrowserOpt = NoBrowserOption();
        var priorityOpt = new Option<int?>("--priority") { Description = "Placement tie-breaker; higher wins." };
        var tagOpt = new Option<string[]>("--tag") { Description = "Placement tag (repeatable).", Arity = ArgumentArity.ZeroOrMore };

        cmd.Options.Add(nameOpt);
        cmd.Options.Add(rootOpt);
        cmd.Options.Add(clientIdOpt);
        cmd.Options.Add(clientSecretOpt);
        cmd.Options.Add(noBrowserOpt);
        cmd.Options.Add(priorityOpt);
        cmd.Options.Add(tagOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var clientSecret = parseResult.GetValue(clientSecretOpt);
            if (string.IsNullOrEmpty(clientSecret)
                && ctx.Env.EnvironmentVariables.TryGetValue("PSPS_GDRIVE_CLIENT_SECRET", out var fromEnv)
                && !string.IsNullOrEmpty(fromEnv))
            {
                clientSecret = fromEnv;
            }

            var client = ctx.CreateClient(parseResult);

            // The listener is opened first: its URL is the redirect the consent URL is built around.
            using var listener = new LoopbackListener();
            var start = await client
                .BeginPartitionOAuthAsync(Gdrive, listener.RedirectUri, parseResult.GetValue(clientIdOpt), clientSecret, tenant: null, ct)
                .ConfigureAwait(false);

            var code = await AuthoriseAsync(ctx, listener, start, parseResult.GetValue(noBrowserOpt), ct).ConfigureAwait(false);

            // No config: the client credentials this flow ran as are already held with the pending state on
            // the server, which merges them into the partition itself. Sending them again would put the
            // secret on the wire twice for nothing.
            var tags = parseResult.GetValue(tagOpt) ?? [];
            var create = new PartitionCreateModel(
                parseResult.GetValue(nameOpt)!,
                Gdrive,
                parseResult.GetValue(rootOpt),
                [],
                tags.Length == 0 ? null : tags,
                parseResult.GetValue(priorityOpt));

            var partition = await client.AddPartitionWithOAuthAsync(create, start.State, code, ct).ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"added partition '{partition.Name}' ({partition.Id}).");
        });

        return cmd;
    }

    /// <summary><c>psps partition add onedrive</c> (FS §17, §4.2; DS §7.3, ADR-0022). The same loopback
    /// flow as <see cref="BuildAddGdrive"/>, but the OneDrive OAuth client is PUBLIC (no client secret at
    /// all is the normal case): <c>--client-secret</c>/<c>PSPS_ONEDRIVE_CLIENT_SECRET</c> exist only for a
    /// confidential registration a tenant admin insists on, and the server never demands one for this
    /// provider.
    ///
    /// <para><c>--drive-id</c>/<c>--tenant</c> go straight into the partition's config, the same as any
    /// other non-secret field — unlike the client credentials, which the server keeps with the pending OAuth
    /// state and merges in itself, these are never resolved server-side.</para></summary>
    private static Command BuildAddOnedrive(CliContext ctx)
    {
        var cmd = new Command(Onedrive, "Add a OneDrive partition (authorises in a browser).");
        var nameOpt = new Option<string>("--name") { Description = "Partition name.", Required = true };
        var rootOpt = new Option<string?>("--root") { Description = "Folder inside the account (default 'ps-ps')." };
        var clientIdOpt = new Option<string?>("--client-id") { Description = "OAuth client id; defaults to the server's providers.onedrive.clientId." };
        var clientSecretOpt = new Option<string?>("--client-secret") { Description = "OAuth client secret, for a confidential registration; defaults to PSPS_ONEDRIVE_CLIENT_SECRET. Most registrations need none (ADR-0022)." };
        var driveIdOpt = new Option<string?>("--drive-id") { Description = "Drive to use (e.g. a SharePoint document library); default the signed-in user's own." };
        var tenantOpt = new Option<string?>("--tenant") { Description = "Entra ID authority the partition refreshes against (default 'common')." };
        var noBrowserOpt = NoBrowserOption();
        var priorityOpt = new Option<int?>("--priority") { Description = "Placement tie-breaker; higher wins." };
        var tagOpt = new Option<string[]>("--tag") { Description = "Placement tag (repeatable).", Arity = ArgumentArity.ZeroOrMore };

        cmd.Options.Add(nameOpt);
        cmd.Options.Add(rootOpt);
        cmd.Options.Add(clientIdOpt);
        cmd.Options.Add(clientSecretOpt);
        cmd.Options.Add(driveIdOpt);
        cmd.Options.Add(tenantOpt);
        cmd.Options.Add(noBrowserOpt);
        cmd.Options.Add(priorityOpt);
        cmd.Options.Add(tagOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var clientSecret = parseResult.GetValue(clientSecretOpt);
            if (string.IsNullOrEmpty(clientSecret)
                && ctx.Env.EnvironmentVariables.TryGetValue("PSPS_ONEDRIVE_CLIENT_SECRET", out var fromEnv)
                && !string.IsNullOrEmpty(fromEnv))
            {
                clientSecret = fromEnv;
            }

            var tenant = parseResult.GetValue(tenantOpt) is { Length: > 0 } t ? t : null;
            var client = ctx.CreateClient(parseResult);

            // The listener is opened first: its URL is the redirect the consent URL is built around. The
            // tenant travels here too, not only in the create config below: Start() has to build the
            // tenant-specific consent URL before a partition exists to carry it.
            using var listener = new LoopbackListener();
            var start = await client
                .BeginPartitionOAuthAsync(Onedrive, listener.RedirectUri, parseResult.GetValue(clientIdOpt), clientSecret, tenant, ct)
                .ConfigureAwait(false);

            var code = await AuthoriseAsync(ctx, listener, start, parseResult.GetValue(noBrowserOpt), ct).ConfigureAwait(false);

            var config = new JsonObject();
            if (parseResult.GetValue(driveIdOpt) is { Length: > 0 } driveId)
            {
                config["driveId"] = driveId;
            }

            if (tenant is not null)
            {
                config["tenant"] = tenant;
            }

            var tags = parseResult.GetValue(tagOpt) ?? [];
            var create = new PartitionCreateModel(
                parseResult.GetValue(nameOpt)!,
                Onedrive,
                parseResult.GetValue(rootOpt),
                config,
                tags.Length == 0 ? null : tags,
                parseResult.GetValue(priorityOpt));

            var partition = await client.AddPartitionWithOAuthAsync(create, start.State, code, ct).ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"added partition '{partition.Name}' ({partition.Id}).");
        });

        return cmd;
    }

    /// <summary><c>psps partition add dropbox</c> (FS §17, §4.2; DS §7.5, ADR-0022). The same loopback flow
    /// as <see cref="BuildAddOnedrive"/>: the Dropbox app is a PUBLIC client (no app secret at all is the
    /// normal case), so <c>--app-secret</c>/<c>PSPS_DROPBOX_APP_SECRET</c> exist only for an app set up as a
    /// confidential client, and the server never demands one for this provider. Unlike OneDrive there is no
    /// <c>--tenant</c> or <c>--drive-id</c>: Dropbox has no notion of either.</summary>
    private static Command BuildAddDropbox(CliContext ctx)
    {
        var cmd = new Command(Dropbox, "Add a Dropbox partition (authorises in a browser).");
        var nameOpt = new Option<string>("--name") { Description = "Partition name.", Required = true };
        var rootOpt = new Option<string?>("--root") { Description = "Folder inside the account (default 'ps-ps')." };
        var appKeyOpt = new Option<string?>("--app-key") { Description = "App key; defaults to the server's providers.dropbox.appKey." };
        var appSecretOpt = new Option<string?>("--app-secret") { Description = "App secret, for a confidential app; defaults to PSPS_DROPBOX_APP_SECRET. Most apps need none (ADR-0022)." };
        var noBrowserOpt = NoBrowserOption();
        var priorityOpt = new Option<int?>("--priority") { Description = "Placement tie-breaker; higher wins." };
        var tagOpt = new Option<string[]>("--tag") { Description = "Placement tag (repeatable).", Arity = ArgumentArity.ZeroOrMore };

        cmd.Options.Add(nameOpt);
        cmd.Options.Add(rootOpt);
        cmd.Options.Add(appKeyOpt);
        cmd.Options.Add(appSecretOpt);
        cmd.Options.Add(noBrowserOpt);
        cmd.Options.Add(priorityOpt);
        cmd.Options.Add(tagOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var appSecret = parseResult.GetValue(appSecretOpt);
            if (string.IsNullOrEmpty(appSecret)
                && ctx.Env.EnvironmentVariables.TryGetValue("PSPS_DROPBOX_APP_SECRET", out var fromEnv)
                && !string.IsNullOrEmpty(fromEnv))
            {
                appSecret = fromEnv;
            }

            var client = ctx.CreateClient(parseResult);

            // The listener is opened first: its URL is the redirect the consent URL is built around.
            using var listener = new LoopbackListener();
            var start = await client
                .BeginPartitionOAuthAsync(Dropbox, listener.RedirectUri, parseResult.GetValue(appKeyOpt), appSecret, tenant: null, ct)
                .ConfigureAwait(false);

            var code = await AuthoriseAsync(ctx, listener, start, parseResult.GetValue(noBrowserOpt), ct).ConfigureAwait(false);

            // No config: the client credentials this flow ran as are already held with the pending state on
            // the server, which merges them into the partition itself. Sending them again would put the
            // secret on the wire twice for nothing.
            var tags = parseResult.GetValue(tagOpt) ?? [];
            var create = new PartitionCreateModel(
                parseResult.GetValue(nameOpt)!,
                Dropbox,
                parseResult.GetValue(rootOpt),
                [],
                tags.Length == 0 ? null : tags,
                parseResult.GetValue(priorityOpt));

            var partition = await client.AddPartitionWithOAuthAsync(create, start.State, code, ct).ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"added partition '{partition.Name}' ({partition.Id}).");
        });

        return cmd;
    }

    /// <summary><c>psps partition reauth &lt;name|id&gt;</c> (FS §4.3): the same loopback flow against a
    /// partition that already exists. Only <c>config.refreshToken</c> is replaced, and the server runs a
    /// health check afterwards — which is what clears an <c>unreachable (authFailure)</c> partition.</summary>
    private static Command BuildReauth(CliContext ctx)
    {
        var cmd = new Command("reauth", "Re-authorise a partition whose OAuth grant has expired or been revoked (FS 4.3).");
        var idArg = new Argument<string>("idOrName");
        var noBrowserOpt = NoBrowserOption();
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(noBrowserOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var idOrName = parseResult.GetValue(idArg)!;
            var client = ctx.CreateClient(parseResult);

            using var listener = new LoopbackListener();
            var start = await client.BeginReauthAsync(idOrName, listener.RedirectUri, ct).ConfigureAwait(false);
            var code = await AuthoriseAsync(ctx, listener, start, parseResult.GetValue(noBrowserOpt), ct).ConfigureAwait(false);
            var partition = await client.CompleteReauthAsync(idOrName, start.State, code, ct).ConfigureAwait(false);

            return WriteResult(ctx, parseResult, partition, $"re-authorised partition '{partition.Name}'.");
        });

        return cmd;
    }

    private static Option<bool> NoBrowserOption() =>
        new("--no-browser") { Description = "Print the authorisation URL instead of opening a browser (headless hosts, SSH sessions)." };

    /// <summary>Sends the user to the consent URL and waits for the provider to redirect the browser back to
    /// <paramref name="listener"/>. The prompt goes to STDERR, not stdout: it is interaction rather than
    /// result, and keeping it off stdout leaves <c>--json</c> parseable.</summary>
    private static async Task<string> AuthoriseAsync(
        CliContext ctx,
        LoopbackListener listener,
        OAuthStartModel start,
        bool noBrowser,
        CancellationToken ct)
    {
        var err = ctx.Env.Err;
        err.WriteLine(!noBrowser && BrowserLauncher.TryOpen(start.AuthorizationUrl)
            ? "Opening your browser to authorise ps-ps. If nothing opens, use this URL:"
            : "Open this URL in a browser to authorise ps-ps:");
        err.WriteLine(start.AuthorizationUrl);
        err.WriteLine("Waiting for the authorisation to come back...");

        return await listener.WaitForCodeAsync(start.State, LoopbackListener.DefaultTimeout, ct).ConfigureAwait(false);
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

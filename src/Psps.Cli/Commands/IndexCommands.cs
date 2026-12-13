using System.CommandLine;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using Psps.Client;
using Psps.Core.Abstractions.Storage;
using Psps.Core.Paths;

namespace Psps.Cli.Commands;

/// <summary><c>psps index snapshot|list|restore|rescan|rebuild</c> (FS §11, §17).
///
/// <para><c>snapshot</c> and <c>list</c> talk to a running server like every other command. <c>restore</c> is
/// the odd one out and deliberately so: it exists for the case where there IS no server — the index is gone —
/// so it takes provider credentials on the command line, builds the adapter in this process (DS §11), and
/// writes the database into a data directory the server has not started over yet.</para></summary>
public static class IndexCommands
{
    /// <summary>The same interval <c>psps migrate</c> and <c>psps scrub</c> poll at.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private const string LocalFs = "localfs";
    private const string S3 = "s3";

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("index", "Snapshot, list, restore and reconcile the index (admin).");
        root.Subcommands.Add(BuildSnapshot(ctx));
        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildRestore(ctx));
        root.Subcommands.Add(BuildRescan(ctx));
        root.Subcommands.Add(BuildRebuild(ctx));
        return root;
    }

    private static Command BuildSnapshot(CliContext ctx)
    {
        var cmd = new Command("snapshot", "Write a copy of the index to the backup partitions now.");
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var json = ctx.IsJson(parseResult);
            var client = ctx.CreateClient(parseResult);
            var job = await client.SnapshotIndexAsync(ct).ConfigureAwait(false);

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

            var terminal = await client.WatchJobAsync(job.Id, PollInterval, null, ct).ConfigureAwait(false);

            if (json)
            {
                Output.WriteJson(ctx.Env.Out, terminal);
            }
            else if (terminal.Status == "succeeded")
            {
                // The NAME, because that is what `psps index restore --snapshot` takes.
                ctx.Env.Out.WriteLine(
                    $"snapshot {Reported(terminal.Result, "name") ?? "?"} written to {Count(terminal.Result, "partitionIds")} partition(s)");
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

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List the index snapshots the server knows about.");

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var snapshots = await client.ListIndexSnapshotsAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, snapshots);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"NAME",-34} {"PARTITION",-20} {"SIZE",12}  CREATED");
            foreach (var snapshot in snapshots)
            {
                ctx.Env.Out.WriteLine(
                    $"{snapshot.Name,-34} {snapshot.Partition?.Name ?? "-",-20} {snapshot.Size,12}  " +
                    snapshot.CreatedAt.ToString("u", CultureInfo.InvariantCulture));
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary><c>psps index rescan</c> (FS §11, §17): <c>psps partition rescan</c> for every partition,
    /// one after another rather than all at once — a rescan reads every object on an account, and four of
    /// them in parallel is four accounts being hammered at once.</summary>
    private static Command BuildRescan(CliContext ctx)
    {
        var cmd = new Command("rescan", "Reconcile every partition's provider tree with the index.");
        var adoptOpt = AdoptOption();
        cmd.Options.Add(adoptOpt);

        cmd.SetAction((parseResult, ct) =>
            RescanEveryPartitionAsync(ctx, parseResult, parseResult.GetValue(adoptOpt), rebuild: false, ct));

        return cmd;
    }

    /// <summary><c>psps index rebuild</c> (FS §11, §17): the same walk, said out loud as what it is — the
    /// last resort when both the server and every snapshot are gone. It ends with the list of things a walk
    /// of the providers CANNOT bring back, because a user who is not told is a user who sits waiting for
    /// their API keys and share links to come back.</summary>
    private static Command BuildRebuild(CliContext ctx)
    {
        var cmd = new Command("rebuild", "Rescan every partition and report what a rebuild cannot recover.");
        var adoptOpt = AdoptOption();
        cmd.Options.Add(adoptOpt);

        cmd.SetAction((parseResult, ct) =>
            RescanEveryPartitionAsync(ctx, parseResult, parseResult.GetValue(adoptOpt), rebuild: true, ct));

        return cmd;
    }

    private static Option<bool> AdoptOption() =>
        new("--adopt-missing-as-deleted")
        {
            Description = "Hide files whose objects have vanished, instead of only flagging them.",
        };

    /// <summary>FS §11's list, as data so both the text and the <c>--json</c> form of <c>rebuild</c> carry
    /// it: what a walk of the providers brings back, and what only the index ever held.</summary>
    private static readonly string[] Recovered =
        ["canonical files", "non-empty folders", "trash entries (from their sidecars)"];

    private static readonly string[] NotRecovered =
        ["empty folders", "dedup references", "share links", "API keys", "rules"];

    /// <summary>One rescan per partition, in list order, each waited for before the next one starts.
    ///
    /// <para>A partition the sweep cannot finish is reported and STEPPED OVER, whether the server refused to
    /// start the job at all (a <c>409</c> because a folder move holds that partition's paths) or the job
    /// itself failed. The other accounts are still worth reconciling, and a sweep that abandoned them over
    /// one busy partition would be the opposite of what <c>psps index rescan</c> is for. The command exits
    /// non-zero at the end if any partition was left out.</para></summary>
    private static async Task<int> RescanEveryPartitionAsync(
        CliContext ctx,
        ParseResult parseResult,
        bool adoptMissingAsDeleted,
        bool rebuild,
        CancellationToken ct)
    {
        var json = ctx.IsJson(parseResult);
        var client = ctx.CreateClient(parseResult);
        var partitions = await client.ListPartitionsAsync(ct).ConfigureAwait(false);

        var reports = new List<object>();
        var exit = ExitCodes.Ok;

        foreach (var partition in partitions)
        {
            JobModel terminal;
            try
            {
                var job = await client.RescanPartitionAsync(partition.Id, adoptMissingAsDeleted, ct).ConfigureAwait(false);
                terminal = await client.WatchJobAsync(job.Id, PollInterval, null, ct).ConfigureAwait(false);
            }
            catch (PspsApiException ex)
            {
                exit = ExitCodes.Generic;
                ctx.Env.Err.WriteLine($"error: {partition.Name}: {ex.Code}: {ex.Message}");
                continue;
            }

            if (terminal.Status != "succeeded")
            {
                exit = ExitCodes.Generic;
                ctx.Env.Err.WriteLine(
                    $"error: {partition.Name}: job {terminal.Id} {terminal.Status}" +
                    (string.IsNullOrEmpty(terminal.Error) ? "" : ": " + terminal.Error));
                continue;
            }

            if (json)
            {
                reports.Add(new { partition = partition.Name, result = terminal.Result });
            }
            else
            {
                ctx.Env.Out.WriteLine($"{partition.Name}: {PartitionCommands.RescanLine(terminal.Result)}");
            }
        }

        if (json)
        {
            // A rebuild's caveats are part of its ANSWER, not decoration on the text form: a script that
            // drives a rebuild has exactly the same need to know what is not coming back.
            Output.WriteJson(
                ctx.Env.Out,
                rebuild ? new { partitions = reports, recovered = Recovered, notRecovered = NotRecovered } : (object)reports);

            return exit;
        }

        if (rebuild)
        {
            ctx.Env.Out.WriteLine("recovered: " + string.Join(", ", Recovered));
            ctx.Env.Out.WriteLine("not recovered: " + string.Join(", ", NotRecovered));
        }

        return exit;
    }

    /// <summary><c>psps index restore</c> (FS §11): the bootstrap half of a restore. It reads one provider
    /// account with credentials given on the command line, picks a snapshot out of <c>.psps-index/</c> and
    /// unpacks it into a data directory — then tells the operator the two things that make the restored index
    /// usable: the master key it was taken with, and the rescan that catches up whatever was written after
    /// it.</summary>
    private static Command BuildRestore(CliContext ctx)
    {
        var cmd = new Command("restore", "Install an index snapshot from a provider into a data directory.");

        var fromOpt = new Option<string>("--from") { Description = $"Provider to read the snapshot from: {LocalFs} | {S3}.", Required = true };
        var dataDirOpt = new Option<string>("--data-dir") { Description = "Data directory to install the index into.", Required = true };
        var rootOpt = new Option<string?>("--root") { Description = "Partition root the snapshots live under (default ps-ps)." };
        var snapshotOpt = new Option<string?>("--snapshot") { Description = "Snapshot name (default: the newest one found)." };
        var listOpt = new Option<bool>("--list") { Description = "List the snapshots found and install nothing." };

        var pathOpt = new Option<string?>("--path") { Description = $"{LocalFs}: directory the partition is stored in." };
        var endpointOpt = new Option<string?>("--endpoint") { Description = $"{S3}: bucket endpoint URL." };
        var bucketOpt = new Option<string?>("--bucket") { Description = $"{S3}: bucket name." };
        var accessKeyOpt = new Option<string?>("--access-key") { Description = $"{S3}: access key id." };
        var secretKeyOpt = new Option<string?>("--secret-key") { Description = $"{S3}: secret access key; defaults to the PSPS_S3_SECRET_KEY environment variable." };
        var regionOpt = new Option<string?>("--region") { Description = $"{S3}: signing region (default us-east-1; Cloudflare R2 uses 'auto')." };
        var pathStyleOpt = new Option<bool?>("--path-style") { Description = $"{S3}: path-style addressing (default true; AWS S3 wants false)." };

        foreach (var option in new Option[]
        {
            fromOpt, dataDirOpt, rootOpt, snapshotOpt, listOpt,
            pathOpt, endpointOpt, bucketOpt, accessKeyOpt, secretKeyOpt, regionOpt, pathStyleOpt,
        })
        {
            cmd.Options.Add(option);
        }

        cmd.SetAction(async (parseResult, ct) =>
        {
            var provider = (parseResult.GetValue(fromOpt) ?? "").ToLowerInvariant();
            var dataDir = parseResult.GetValue(dataDirOpt)!;
            var json = ctx.IsJson(parseResult);

            var config = provider switch
            {
                LocalFs => LocalFsConfig(parseResult, pathOpt),
                S3 => S3Config(ctx, parseResult, endpointOpt, bucketOpt, accessKeyOpt, secretKeyOpt, regionOpt, pathStyleOpt),
                _ => throw new CliUsageException($"invalid --from '{provider}' (expected {LocalFs} or {S3})."),
            };

            var root = parseResult.GetValue(rootOpt) is { Length: > 0 } configured ? configured : "ps-ps";
            var factory = ctx.AdapterFactory(provider);
            await using var adapter = await factory
                .CreateAsync(new PartitionConfig("restore", "restore", root, config), ct)
                .ConfigureAwait(false);

            var found = await FindSnapshotsAsync(adapter, ct).ConfigureAwait(false);

            // `--list` is a question, and "there are none" answers it: an empty account is reported on
            // stdout and exits 0. It is only a restore with nothing to INSTALL that has failed.
            if (parseResult.GetValue(listOpt))
            {
                if (json)
                {
                    Output.WriteJson(ctx.Env.Out, found.Select(o => o.Path.Name).ToList());
                }
                else if (found.Count == 0)
                {
                    ctx.Env.Out.WriteLine($"no index snapshots under '{IndexPaths.Prefix}/' on that account");
                }
                else
                {
                    foreach (var snapshot in found)
                    {
                        ctx.Env.Out.WriteLine(snapshot.Path.Name);
                    }
                }

                return ExitCodes.Ok;
            }

            if (found.Count == 0)
            {
                ctx.Env.Err.WriteLine($"error: no index snapshots under '{IndexPaths.Prefix}/' on that account.");
                return ExitCodes.NotFound;
            }

            ObjectInfo chosen;
            if (parseResult.GetValue(snapshotOpt) is { Length: > 0 } wanted)
            {
                var match = found.FirstOrDefault(o => string.Equals(o.Path.Name, wanted, StringComparison.Ordinal));
                if (match is null)
                {
                    ctx.Env.Err.WriteLine($"error: no snapshot named '{wanted}'; run with --list to see what is there.");
                    return ExitCodes.NotFound;
                }

                chosen = match;
            }
            else
            {
                // The names carry the instant they were taken, in a form that sorts by age, which is the only
                // metadata a restore can trust: it is reading a prefix with no index behind it.
                chosen = found[^1];
            }

            var database = Path.Combine(dataDir, "psps.db");
            if (File.Exists(database))
            {
                ctx.Env.Err.WriteLine("error: that data directory already holds an index; refusing to overwrite it.");
                return ExitCodes.Conflict;
            }

            Directory.CreateDirectory(dataDir);
            await InstallAsync(adapter, chosen, database, ct).ConfigureAwait(false);

            var hasKeyFile = File.Exists(Path.Combine(dataDir, "master.key"));
            var hasKeyEnv = ctx.Env.EnvironmentVariables.TryGetValue("PSPS_MASTER_KEY", out var key) && !string.IsNullOrEmpty(key);
            if (!hasKeyFile && !hasKeyEnv)
            {
                ctx.Env.Err.WriteLine(
                    "warning: no master.key in that data directory and PSPS_MASTER_KEY is not set. " +
                    "The server refuses an index whose master key it does not have (its provider secrets are encrypted with it).");
            }

            if (json)
            {
                Output.WriteJson(ctx.Env.Out, new { snapshot = chosen.Path.Name, index = database });
            }
            else
            {
                ctx.Env.Out.WriteLine($"restored {chosen.Path.Name} into {database}");
                ctx.Env.Out.WriteLine("next: start the server with the same master key it was taken with,");
                ctx.Env.Out.WriteLine("then run 'psps index rescan' to reconcile anything written after the snapshot.");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary>The snapshots on one account, oldest first. Non-recursive and filtered by
    /// <see cref="IndexPaths.IsSnapshotName"/>: the prefix is not ours exclusively, and anything else under it
    /// is somebody else's file.</summary>
    private static async Task<List<ObjectInfo>> FindSnapshotsAsync(IStorageAdapter adapter, CancellationToken ct)
    {
        var found = new List<ObjectInfo>();

        await foreach (var entry in adapter.ListAsync(IndexPaths.PrefixPath, recursive: false, ct).ConfigureAwait(false))
        {
            if (!entry.IsFolder && IndexPaths.IsSnapshotName(entry.Path.Name))
            {
                found.Add(entry);
            }
        }

        found.Sort((left, right) => string.CompareOrdinal(left.Path.Name, right.Path.Name));
        return found;
    }

    private static async Task InstallAsync(IStorageAdapter adapter, ObjectInfo snapshot, string database, CancellationToken ct)
    {
        try
        {
            await using var source = await adapter.OpenReadAsync(snapshot.Ref, null, ct).ConfigureAwait(false);
            await using var gzip = new GZipStream(source, CompressionMode.Decompress);
            await using var file = new FileStream(database, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true);
            await gzip.CopyToAsync(file, ct).ConfigureAwait(false);
        }
        catch
        {
            // A half-written psps.db is worse than none: the next start would migrate it and call it the
            // index. The file goes, and the failure is reported.
            TryDelete(database);
            throw;
        }
    }

    private static void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The original failure is the one worth reporting.
        }
    }

    private static JsonObject LocalFsConfig(ParseResult parseResult, Option<string?> pathOpt)
    {
        var path = parseResult.GetValue(pathOpt);
        if (string.IsNullOrEmpty(path))
        {
            throw new CliUsageException($"--path is required with --from {LocalFs}.");
        }

        return new JsonObject { ["path"] = path };
    }

    private static JsonObject S3Config(
        CliContext ctx,
        ParseResult parseResult,
        Option<string?> endpointOpt,
        Option<string?> bucketOpt,
        Option<string?> accessKeyOpt,
        Option<string?> secretKeyOpt,
        Option<string?> regionOpt,
        Option<bool?> pathStyleOpt)
    {
        var endpoint = Required(parseResult.GetValue(endpointOpt), "--endpoint");
        var bucket = Required(parseResult.GetValue(bucketOpt), "--bucket");
        var accessKey = Required(parseResult.GetValue(accessKeyOpt), "--access-key");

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
            ["endpoint"] = endpoint,
            ["bucket"] = bucket,
            ["accessKeyId"] = accessKey,
            ["secretAccessKey"] = secretKey,
            ["forcePathStyle"] = parseResult.GetValue(pathStyleOpt) ?? true,

            // The adapter's config demands a capacity because a bucket reports none of its own (DS §7.2);
            // this adapter only ever lists and reads one object, and nothing here places anything, so the
            // figure is a placeholder rather than something to ask the operator for.
            ["capacityBytes"] = 1,
        };

        if (parseResult.GetValue(regionOpt) is { Length: > 0 } region)
        {
            config["region"] = region;
        }

        return config;
    }

    private static string Required(string? value, string option) =>
        string.IsNullOrEmpty(value) ? throw new CliUsageException($"{option} is required with --from {S3}.") : value;

    private static string? Reported(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Count(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.Array
            ? value.GetArrayLength()
            : 0;
}

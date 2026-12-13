using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary><c>psps jobs list|show|cancel|requeue|watch</c> (FS §16, §17). <c>watch</c> is the only one that
/// does more than a single request: it polls until the job finishes, printing a progress line each time
/// something changed, and exits non-zero when the job did not succeed.</summary>
public static class JobsCommands
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("jobs", "Inspect, cancel and re-queue background jobs.");
        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildShow(ctx));
        root.Subcommands.Add(BuildCancel(ctx));
        root.Subcommands.Add(BuildRequeue(ctx));
        root.Subcommands.Add(BuildWatch(ctx));
        return root;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List jobs, newest first.");
        var statusOpt = new Option<string?>("--status") { Description = "queued | running | succeeded | failed | cancelled." };
        var kindOpt = new Option<string?>("--kind") { Description = "Job kind (folder-move, trash-purge, ...)." };
        var limitOpt = new Option<int?>("--limit") { Description = "Maximum rows to return." };
        cmd.Options.Add(statusOpt);
        cmd.Options.Add(kindOpt);
        cmd.Options.Add(limitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var page = await client
                .ListJobsAsync(parseResult.GetValue(statusOpt), parseResult.GetValue(kindOpt), null, parseResult.GetValue(limitOpt), ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, page);
                return ExitCodes.Ok;
            }

            if (page.Items.Count == 0)
            {
                ctx.Env.Out.WriteLine("no jobs");
                return ExitCodes.Ok;
            }

            foreach (var job in page.Items)
            {
                ctx.Env.Out.WriteLine($"{job.Id}  {job.Kind,-14} {job.Status,-9} {Output.FormatMtime(job.CreatedAt)}  {Describe(job)}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildShow(CliContext ctx)
    {
        var cmd = new Command("show", "Show one job.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var job = await client.GetJobAsync(parseResult.GetValue(idArg)!, ct).ConfigureAwait(false);
            return Write(ctx, parseResult, job);
        });

        return cmd;
    }

    private static Command BuildCancel(CliContext ctx)
    {
        var cmd = new Command("cancel", "Cancel a queued or running job (admin).");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var job = await client.CancelJobAsync(parseResult.GetValue(idArg)!, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, job);
                return ExitCodes.Ok;
            }

            // A running job is only ASKED to stop; saying "cancelled" while it is still working would be a lie.
            ctx.Env.Out.WriteLine(job.Status == "cancelled"
                ? $"{job.Id} cancelled"
                : $"{job.Id} cancellation requested");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildRequeue(CliContext ctx)
    {
        var cmd = new Command("requeue", "Re-queue a failed or cancelled job from its checkpoint (admin).");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var job = await client.RequeueJobAsync(parseResult.GetValue(idArg)!, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, job);
                return ExitCodes.Ok;
            }

            // "re-queued", not "running": the runner picks it up on its next pass, and `jobs watch` is how
            // the caller follows it from here.
            ctx.Env.Out.WriteLine($"{job.Id} re-queued");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildWatch(CliContext ctx)
    {
        var cmd = new Command("watch", "Follow a job until it finishes; exits non-zero if it did not succeed.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var json = ctx.IsJson(parseResult);

            string? lastLine = null;
            var terminal = await client
                .WatchJobAsync(
                    parseResult.GetValue(idArg)!,
                    PollInterval,
                    job =>
                    {
                        if (json)
                        {
                            return;
                        }

                        var line = $"{job.Status}  {Describe(job)}";
                        if (line != lastLine)
                        {
                            lastLine = line;
                            ctx.Env.Out.WriteLine(line);
                        }
                    },
                    ct)
                .ConfigureAwait(false);

            if (json)
            {
                Output.WriteJson(ctx.Env.Out, terminal);
            }
            else if (terminal.Status != "succeeded" && !string.IsNullOrEmpty(terminal.Error))
            {
                ctx.Env.Err.WriteLine($"error: {terminal.Error}");
            }
            else
            {
                WriteResult(ctx, terminal);
            }

            return terminal.Status == "succeeded" ? ExitCodes.Ok : ExitCodes.Generic;
        });

        return cmd;
    }

    private static int Write(CliContext ctx, ParseResult parseResult, JobModel job)
    {
        if (ctx.IsJson(parseResult))
        {
            Output.WriteJson(ctx.Env.Out, job);
            return ExitCodes.Ok;
        }

        ctx.Env.Out.WriteLine($"id        {job.Id}");
        ctx.Env.Out.WriteLine($"kind      {job.Kind}");
        ctx.Env.Out.WriteLine($"status    {job.Status}{(job.CancelRequested && job.Status == "running" ? " (cancelling)" : "")}");
        ctx.Env.Out.WriteLine($"created   {Output.FormatMtime(job.CreatedAt)}");
        if (job.StartedAt is { } started)
        {
            ctx.Env.Out.WriteLine($"started   {Output.FormatMtime(started)}");
        }

        if (job.FinishedAt is { } finished)
        {
            ctx.Env.Out.WriteLine($"finished  {Output.FormatMtime(finished)}");
        }

        ctx.Env.Out.WriteLine($"progress  {Describe(job)}");
        if (!string.IsNullOrEmpty(job.Error))
        {
            ctx.Env.Out.WriteLine($"error     {job.Error}");
        }

        WriteResult(ctx, job);
        return ExitCodes.Ok;
    }

    /// <summary>The report a succeeded job left behind (a rescan's counts, a drain's totals). Indented JSON
    /// rather than a one-line summary: every kind reports a different shape, and the CLI has no business
    /// pretending it knows which.</summary>
    private static void WriteResult(CliContext ctx, JobModel job)
    {
        if (job.Result is not { } result || result.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            return;
        }

        ctx.Env.Out.WriteLine("result");
        Output.WriteJson(ctx.Env.Out, result);
    }

    /// <summary>The one-line progress summary: "-" until the job has checkpointed something.</summary>
    private static string Describe(JobModel job)
    {
        if (job.Progress is not { } p)
        {
            return "-";
        }

        var done = p.Done.ToString(CultureInfo.InvariantCulture);
        var total = p.Total.ToString(CultureInfo.InvariantCulture);
        var item = string.IsNullOrEmpty(p.CurrentItem) ? "" : $" {p.CurrentItem}";
        return $"{done}/{total}{item}";
    }
}

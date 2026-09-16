using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary><c>psps rebalance plan [--mode rules|even] [--dry-run]</c> and
/// <c>psps rebalance apply &lt;planId&gt; [--no-wait]</c> (FS §9, §17).
///
/// <para>The two halves are deliberately separate commands: a rebalance moves real bytes between providers,
/// so an operator gets to LOOK at the moves — as a table, with the estimate — and then apply the plan they
/// looked at. <c>--dry-run</c> is for the look alone; it stores nothing, so there is no id to apply
/// afterwards.</para></summary>
public static class RebalanceCommands
{
    /// <summary>The same interval <c>psps migrate</c> and <c>psps partition drain</c> poll at.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private const string DefaultMode = "even";

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("rebalance", "Plan and apply moves that re-home content across partitions (admin).");
        root.Subcommands.Add(BuildPlan(ctx));
        root.Subcommands.Add(BuildApply(ctx));
        return root;
    }

    private static Command BuildPlan(CliContext ctx)
    {
        var cmd = new Command("plan", "Compute a rebalance plan without moving anything.");
        var modeOpt = new Option<string>("--mode") { Description = $"rules | even (default {DefaultMode})." };
        var dryRunOpt = new Option<bool>("--dry-run") { Description = "Do not store the plan; print it and forget it." };
        cmd.Options.Add(modeOpt);
        cmd.Options.Add(dryRunOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var mode = parseResult.GetValue(modeOpt) ?? DefaultMode;
            if (mode is not ("rules" or "even"))
            {
                throw new CliUsageException($"invalid mode '{mode}' (expected rules or even).");
            }

            var dryRun = parseResult.GetValue(dryRunOpt);
            var client = ctx.CreateClient(parseResult);
            var plan = await client.PlanRebalanceAsync(mode, dryRun, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, plan);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"BLOB",-30} {"FROM",-30} {"TO",-30} {"SIZE",14}");
            foreach (var move in plan.Moves)
            {
                ctx.Env.Out.WriteLine($"{move.BlobId,-30} {move.From,-30} {move.To,-30} {move.Size,14}");
            }

            // The id is what `apply` takes, so it is printed only when there IS one: a dry run was never
            // stored and cannot be applied.
            var summary = $"({plan.Moves.Count} move(s), estimated {plan.EstimatedBytes.ToString(CultureInfo.InvariantCulture)} bytes)";
            ctx.Env.Out.WriteLine(plan.Id is { } id ? $"plan {id} {summary}" : $"dry run {summary}");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildApply(CliContext ctx)
    {
        var cmd = new Command("apply", "Execute a stored rebalance plan.");
        var planArg = new Argument<string>("planId") { Description = "The id `rebalance plan` printed." };
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(planArg);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var planId = parseResult.GetValue(planArg)!;
            var json = ctx.IsJson(parseResult);

            var client = ctx.CreateClient(parseResult);
            var job = await client.ApplyRebalanceAsync(planId, ct).ConfigureAwait(false);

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
                ctx.Env.Out.WriteLine(
                    $"moved {Reported(terminal.Result, "moved")} ({Reported(terminal.Result, "bytes")} bytes), " +
                    $"skipped {Reported(terminal.Result, "skipped")}");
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

    /// <summary>A number the job itself reported, or <c>?</c> for a server that reported nothing. Never a
    /// count the client made up: only the server knows what actually moved.</summary>
    private static string Reported(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty(name, out var value)
        && value.TryGetInt64(out var number)
            ? number.ToString(CultureInfo.InvariantCulture)
            : "?";
}

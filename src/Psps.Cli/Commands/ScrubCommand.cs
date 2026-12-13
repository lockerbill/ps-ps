using System.CommandLine;
using System.Globalization;
using System.Text.Json;

namespace Psps.Cli.Commands;

/// <summary><c>psps scrub [--level metadata|full] [--partition] [--sample 5] [--no-wait]</c> (FS §8.2, §17).
///
/// <para>A scrub is always a job — it reads every object on every provider — so the command waits for it by
/// default and prints what the job itself reported. The counts come off the job's own <c>result</c>: only the
/// server knows how many blobs were actually checked, and a client that guessed would be reporting on a sweep
/// it did not watch.</para></summary>
public static class ScrubCommand
{
    /// <summary>The same interval <c>psps migrate</c> and <c>psps rebalance apply</c> poll at.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    private const string DefaultLevel = "metadata";

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("scrub", "Verify stored blobs against their providers (admin).");
        var levelOpt = new Option<string>("--level") { Description = $"metadata | full (default {DefaultLevel})." };
        var partitionOpt = new Option<string>("--partition") { Description = "Only this partition (name or id)." };
        var sampleOpt = new Option<double?>("--sample") { Description = "Percentage of blobs a full scrub checks (0-100)." };
        var noWaitOpt = new Option<bool>("--no-wait") { Description = "Do not wait for the scrub; print its job id and exit." };
        cmd.Options.Add(levelOpt);
        cmd.Options.Add(partitionOpt);
        cmd.Options.Add(sampleOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var level = parseResult.GetValue(levelOpt) ?? DefaultLevel;
            if (level is not ("metadata" or "full"))
            {
                throw new CliUsageException($"invalid level '{level}' (expected metadata or full).");
            }

            var sample = parseResult.GetValue(sampleOpt);
            if (sample is < 0 or > 100)
            {
                throw new CliUsageException("--sample must be between 0 and 100.");
            }

            var json = ctx.IsJson(parseResult);
            var client = ctx.CreateClient(parseResult);
            var job = await client.ScrubAsync(level, parseResult.GetValue(partitionOpt), sample, ct).ConfigureAwait(false);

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
                ctx.Env.Out.WriteLine(Summarise(terminal.Result));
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

    /// <summary>What the scrub found, as one line. <c>checked</c> and <c>ok</c> are always there — a clean
    /// sweep should read as a clean sweep rather than as silence — and every other verdict appears only when
    /// it happened, so damage is not buried in a row of zeroes.</summary>
    private static string Summarise(JsonElement? result)
    {
        var parts = new List<string>
        {
            $"checked {Reported(result, "checked")}",
            $"ok {Reported(result, "ok")}",
        };

        foreach (var (name, label) in Verdicts)
        {
            if (Number(result, name) is > 0)
            {
                parts.Add($"{label} {Reported(result, name)}");
            }
        }

        return string.Join(", ", parts);
    }

    /// <summary>The job result's field names and the FS §8.2 wire words they are reported as.</summary>
    private static readonly (string Name, string Label)[] Verdicts =
    [
        ("missing", "missing"),
        ("sizeMismatch", "size-mismatch"),
        ("hashMismatch", "hash-mismatch"),
        ("unverifiable", "unverifiable"),
        ("skipped", "skipped"),
    ];

    /// <summary>A number the job itself reported, or <c>?</c> for a server that reported nothing. Never a
    /// count the client made up.</summary>
    private static string Reported(JsonElement? result, string name) =>
        Number(result, name)?.ToString(CultureInfo.InvariantCulture) ?? "?";

    private static long? Number(JsonElement? result, string name) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty(name, out var value)
        && value.TryGetInt64(out var number)
            ? number
            : null;
}

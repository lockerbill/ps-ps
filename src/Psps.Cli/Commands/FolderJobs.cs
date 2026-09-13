using System.CommandLine;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary>The half of <c>mv</c>, <c>cp</c> and <c>rm</c> that deals with a folder operation coming back as a
/// job (FS §3.3, §17): by default the command waits for it and reports the outcome, so <c>mv</c> still means
/// "when this returns, it has moved"; <c>--no-wait</c> prints the job id and returns at once, leaving the
/// caller to follow it with <c>psps jobs watch</c>.</summary>
internal static class FolderJobs
{
    /// <summary>Short enough that a small folder job feels synchronous, long enough not to hammer the server
    /// on a big one. <c>psps jobs watch</c>, which a human reads, polls once a second instead.</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public static Option<bool> NoWaitOption() =>
        new("--no-wait") { Description = "Do not wait for the folder job to finish; print its id and exit." };

    /// <summary>Waits for <paramref name="job"/> (or not) and maps the result to output and an exit code.
    /// <paramref name="successLine"/> is what the command would have printed had the work been synchronous;
    /// the job id is appended so the run can be found again in <c>psps jobs list</c>.</summary>
    public static async Task<int> FinishAsync(
        CliContext ctx,
        ParseResult parseResult,
        PspsClient client,
        JobModel job,
        bool noWait,
        string successLine,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(job);

        var json = ctx.IsJson(parseResult);

        if (noWait)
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
            ctx.Env.Out.WriteLine($"{successLine} (job {terminal.Id})");
        }
        else
        {
            ctx.Env.Err.WriteLine($"error: job {terminal.Id} {terminal.Status}{(string.IsNullOrEmpty(terminal.Error) ? "" : ": " + terminal.Error)}");
        }

        return terminal.Status == "succeeded" ? ExitCodes.Ok : ExitCodes.Generic;
    }
}

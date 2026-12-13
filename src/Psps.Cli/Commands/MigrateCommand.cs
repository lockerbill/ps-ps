using System.CommandLine;
using System.Globalization;
using System.Text.Json;

namespace Psps.Cli.Commands;

/// <summary><c>psps migrate ps:/path --to &lt;partition&gt;</c> (FS §9, §17). Migration is always a job — real
/// bytes cross two providers — so the command waits for it by default and reports what moved, and
/// <c>--no-wait</c> prints the job id for <c>psps jobs watch</c> to follow.
///
/// <para>The byte count comes from the job's own report rather than from anything the client measured: it is
/// the server that knows how much actually moved.</para></summary>
public static class MigrateCommand
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("migrate", "Move one file's content to another partition (admin).");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var toOpt = new Option<string>("--to") { Description = "Target partition name or id.", Required = true };
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(toOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var path = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var to = parseResult.GetValue(toOpt)!;
            var json = ctx.IsJson(parseResult);

            var client = ctx.CreateClient(parseResult);
            var job = await client.MigrateAsync(path.Path.Value, to, ct).ConfigureAwait(false);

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
                ctx.Env.Out.WriteLine($"migrated {path.Path.Value} → {to} ({BytesMoved(terminal.Result)} bytes)");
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

    /// <summary>The <c>bytes</c> the job reported, or <c>?</c> for a server that reported nothing — an older
    /// server, or a job whose report could not be read. Never a number the client made up.</summary>
    private static string BytesMoved(JsonElement? result) =>
        result is { ValueKind: JsonValueKind.Object } report
        && report.TryGetProperty("bytes", out var bytes)
        && bytes.TryGetInt64(out var value)
            ? value.ToString(CultureInfo.InvariantCulture)
            : "?";
}

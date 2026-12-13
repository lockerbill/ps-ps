using System.CommandLine;

namespace Psps.Cli.Commands;

/// <summary><c>psps mv &lt;from&gt; &lt;to&gt;</c> (FS §17). A file move is one request; a folder move is a job
/// (FS §3.3), which this waits for unless <c>--no-wait</c> says otherwise.</summary>
public static class MvCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("mv", "Move or rename a file or folder.");
        var fromArg = new Argument<string>("from") { Description = "Remote path (ps:/...)." };
        var toArg = new Argument<string>("to") { Description = "Remote path (ps:/...)." };
        var overwriteOpt = new Option<bool>("--overwrite") { Description = "Overwrite an existing destination." };
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(fromArg);
        cmd.Arguments.Add(toArg);
        cmd.Options.Add(overwriteOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var from = RemotePath.Require(parseResult.GetValue(fromArg)!);
            var to = RemotePath.Require(parseResult.GetValue(toArg)!);
            var overwrite = parseResult.GetValue(overwriteOpt);
            var client = ctx.CreateClient(parseResult);
            var outcome = await client.MoveAsync(from.Path.Value, to.Path.Value, overwrite, ct).ConfigureAwait(false);

            if (outcome.Job is not null)
            {
                return await FolderJobs.FinishAsync(
                    ctx, parseResult, client, outcome.Job, parseResult.GetValue(noWaitOpt), $"moved to {to.Path.Value}", ct).ConfigureAwait(false);
            }

            var node = outcome.Node!;
            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, node);
            }
            else
            {
                ctx.Env.Out.WriteLine($"moved to {node.Path}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

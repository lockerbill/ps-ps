using System.CommandLine;

namespace Psps.Cli.Commands;

/// <summary><c>psps rm [-r] [--permanent] &lt;path&gt;</c> (FS §17). A recursive folder delete is a job
/// (FS §3.3), which this waits for unless <c>--no-wait</c> says otherwise.</summary>
public static class RmCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("rm", "Delete a file or folder.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var recursiveOpt = new Option<bool>("-r") { Description = "Delete a non-empty folder and its contents." };
        var permanentOpt = new Option<bool>("--permanent") { Description = "Skips the trash: the content is deleted from the provider straight away and cannot be restored. Requires admin scope." };
        var noWaitOpt = FolderJobs.NoWaitOption();
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(recursiveOpt);
        cmd.Options.Add(permanentOpt);
        cmd.Options.Add(noWaitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var recursive = parseResult.GetValue(recursiveOpt);
            var permanent = parseResult.GetValue(permanentOpt);
            var client = ctx.CreateClient(parseResult);
            var outcome = await client.DeleteAsync(remote.Path.Value, recursive, permanent, ct).ConfigureAwait(false);

            if (outcome.Job is not null)
            {
                return await FolderJobs.FinishAsync(
                    ctx, parseResult, client, outcome.Job, parseResult.GetValue(noWaitOpt), $"removed {remote.Path.Value}", ct).ConfigureAwait(false);
            }

            ctx.Env.Out.WriteLine($"removed {remote.Path.Value}");
            return ExitCodes.Ok;
        });

        return cmd;
    }
}

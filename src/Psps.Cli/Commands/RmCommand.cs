using System.CommandLine;

namespace Psps.Cli.Commands;

public static class RmCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("rm", "Delete a file or folder.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var recursiveOpt = new Option<bool>("-r") { Description = "Delete a non-empty folder and its contents." };
        var permanentOpt = new Option<bool>("--permanent") { Description = "Requires admin scope. M1 has no trash yet, so every delete is already permanent (FS §7); this only gates who may ask for it." };
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(recursiveOpt);
        cmd.Options.Add(permanentOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var recursive = parseResult.GetValue(recursiveOpt);
            var permanent = parseResult.GetValue(permanentOpt);
            var client = ctx.CreateClient(parseResult);
            await client.DeleteAsync(remote.Path.Value, recursive, permanent, ct).ConfigureAwait(false);
            ctx.Env.Out.WriteLine($"removed {remote.Path.Value}");

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

using System.CommandLine;

namespace Psps.Cli.Commands;

public static class MvCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("mv", "Move or rename a file or folder.");
        var fromArg = new Argument<string>("from") { Description = "Remote path (ps:/...)." };
        var toArg = new Argument<string>("to") { Description = "Remote path (ps:/...)." };
        var overwriteOpt = new Option<bool>("--overwrite") { Description = "Overwrite an existing destination." };
        cmd.Arguments.Add(fromArg);
        cmd.Arguments.Add(toArg);
        cmd.Options.Add(overwriteOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var from = RemotePath.Require(parseResult.GetValue(fromArg)!);
            var to = RemotePath.Require(parseResult.GetValue(toArg)!);
            var overwrite = parseResult.GetValue(overwriteOpt);
            var client = ctx.CreateClient(parseResult);
            var node = await client.MoveAsync(from.Path.Value, to.Path.Value, overwrite, ct).ConfigureAwait(false);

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

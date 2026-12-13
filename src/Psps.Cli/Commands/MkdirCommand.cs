using System.CommandLine;

namespace Psps.Cli.Commands;

public static class MkdirCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("mkdir", "Create a folder (and its parents).");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var parentsOpt = new Option<bool>("-p") { Description = "Accepted for compatibility: the server always creates parents (mkdir -p is the only behaviour)." };
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(parentsOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var client = ctx.CreateClient(parseResult);
            var (node, created) = await client.MkdirAsync(remote.Path.Value, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, node);
            }
            else
            {
                ctx.Env.Out.WriteLine(created ? $"created {node.Path}" : $"{node.Path} already exists");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

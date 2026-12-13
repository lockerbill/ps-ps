using System.CommandLine;

namespace Psps.Cli.Commands;

public static class CatCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("cat", "Write a file's content to stdout.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        cmd.Arguments.Add(pathArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var client = ctx.CreateClient(parseResult);
            var download = await client.DownloadAsync(remote.Path.Value, null, ct).ConfigureAwait(false);
            await using (download.Content.ConfigureAwait(false))
            await using (var stdout = ctx.Env.OpenStdout())
            {
                await download.Content.CopyToAsync(stdout, ct).ConfigureAwait(false);
                await stdout.FlushAsync(ct).ConfigureAwait(false);
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

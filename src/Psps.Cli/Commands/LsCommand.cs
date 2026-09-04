using System.CommandLine;
using Psps.Client;

namespace Psps.Cli.Commands;

public static class LsCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("ls", "List a folder's children.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...); defaults to the root.", DefaultValueFactory = _ => "ps:/" };
        var longOpt = new Option<bool>("-l") { Description = "Long listing (size, mtime, name)." };
        var recursiveOpt = new Option<bool>("-R") { Description = "List recursively." };
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(longOpt);
        cmd.Options.Add(recursiveOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var recursive = parseResult.GetValue(recursiveOpt);
            var longForm = parseResult.GetValue(longOpt);

            var client = ctx.CreateClient(parseResult);
            var items = new List<NodeModel>();
            string? cursor = null;
            do
            {
                var page = await client.ListAsync(remote.Path.Value, recursive, cursor, null, ct).ConfigureAwait(false);
                items.AddRange(page.Items);
                cursor = page.NextCursor;
            }
            while (cursor is not null);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, items);
                return ExitCodes.Ok;
            }

            foreach (var node in items)
            {
                var display = recursive ? node.Path : node.Name;
                var name = node.Kind == "folder" ? display + "/" : display;
                if (longForm)
                {
                    ctx.Env.Out.WriteLine($"{node.Size,14} {Output.FormatMtime(node.ModifiedAt)} {name}");
                }
                else
                {
                    ctx.Env.Out.WriteLine(name);
                }
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

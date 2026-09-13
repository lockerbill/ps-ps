using System.CommandLine;
using System.Globalization;
using Psps.Client;
using Psps.Core.Paths;

namespace Psps.Cli.Commands;

/// <summary><c>psps trash list|restore|purge|delete</c> (FS §7, §17): what a delete or an overwrite put
/// aside, and the three ways out of it — back to the tree, gone for one entry, gone for a whole window.</summary>
public static class TrashCommands
{
    /// <summary>What <c>--all</c> means on the wire: "older than nothing", i.e. everything.</summary>
    private const string PurgeEverything = "PT0S";

    private const int DefaultLimit = 100;

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("trash", "List, restore and purge deleted files.");
        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildRestore(ctx));
        root.Subcommands.Add(BuildPurge(ctx));
        root.Subcommands.Add(BuildDelete(ctx));
        return root;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List trash entries, newest first.");
        var prefixOpt = new Option<string?>("--path-prefix") { Description = "Only entries whose original path was under this folder." };
        var limitOpt = new Option<int?>("--limit") { Description = "Maximum entries to return." };
        var cursorOpt = new Option<string?>("--cursor") { Description = "Continue a previous page." };
        cmd.Options.Add(prefixOpt);
        cmd.Options.Add(limitOpt);
        cmd.Options.Add(cursorOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var page = await client
                .ListTrashAsync(
                    parseResult.GetValue(cursorOpt),
                    parseResult.GetValue(limitOpt) ?? DefaultLimit,
                    NormalisePrefix(parseResult.GetValue(prefixOpt)),
                    ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, page);
                return ExitCodes.Ok;
            }

            if (page.Items.Count == 0)
            {
                ctx.Env.Out.WriteLine("trash is empty");
                return ExitCodes.Ok;
            }

            foreach (var entry in page.Items)
            {
                ctx.Env.Out.WriteLine(
                    $"{entry.Id}  {entry.Size,12}  {Output.FormatMtime(entry.TrashedAt)}  {entry.Reason,-15} {entry.OriginalPath}");
            }

            if (!string.IsNullOrEmpty(page.NextCursor))
            {
                ctx.Env.Out.WriteLine($"(more: --cursor {page.NextCursor})");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildRestore(CliContext ctx)
    {
        var cmd = new Command("restore", "Put a trash entry back into the tree.");
        var idArg = new Argument<string>("id");
        var toOpt = new Option<string?>("--to") { Description = "Restore to this path instead of the original one (ps:/...)." };
        var overwriteOpt = new Option<bool>("--overwrite") { Description = "Trash whatever live file is in the way instead of failing." };
        cmd.Arguments.Add(idArg);
        cmd.Options.Add(toOpt);
        cmd.Options.Add(overwriteOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var to = parseResult.GetValue(toOpt);
            var client = ctx.CreateClient(parseResult);
            var node = await client
                .RestoreAsync(
                    parseResult.GetValue(idArg)!,
                    string.IsNullOrEmpty(to) ? null : ParsePath(to).Value,
                    parseResult.GetValue(overwriteOpt),
                    ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, node);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"restored {node.Path}");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary>A bulk purge needs the window said out loud: <c>--older-than P30D</c>, or <c>--all</c> for
    /// everything. There is no default, because the obvious one (the configured retention) would delete
    /// content the user never named and the other one (everything) is worse. It also needs an <b>admin</b>
    /// key (FS §7, §13) — unlike <c>trash delete &lt;id&gt;</c>, which purges one named entry with <c>rw</c>.</summary>
    private static Command BuildPurge(CliContext ctx)
    {
        var cmd = new Command("purge", "Permanently delete trash entries older than a window (admin key).");
        var olderThanOpt = new Option<string?>("--older-than") { Description = "ISO-8601 duration, e.g. P30D or PT1H." };
        var allOpt = new Option<bool>("--all") { Description = "Purge every entry, however recent." };
        cmd.Options.Add(olderThanOpt);
        cmd.Options.Add(allOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var olderThan = parseResult.GetValue(olderThanOpt);
            var all = parseResult.GetValue(allOpt);

            if (all && !string.IsNullOrEmpty(olderThan))
            {
                throw new CliUsageException("pass either --older-than or --all, not both.");
            }

            if (!all && string.IsNullOrEmpty(olderThan))
            {
                throw new CliUsageException("purge needs a window: --older-than <duration> (e.g. P30D) or --all.");
            }

            var client = ctx.CreateClient(parseResult);
            var purged = await client.PurgeTrashAsync(all ? PurgeEverything : olderThan!, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, new PurgeResultModel(purged));
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"purged {purged.ToString(CultureInfo.InvariantCulture)} entries");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildDelete(CliContext ctx)
    {
        var cmd = new Command("delete", "Permanently delete one trash entry.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var id = parseResult.GetValue(idArg)!;
            var client = ctx.CreateClient(parseResult);
            await client.PurgeTrashEntryAsync(id, ct).ConfigureAwait(false);
            ctx.Env.Out.WriteLine($"purged {id}");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary>A path written either way: <c>ps:/vol/a.txt</c> like every other command's remote argument,
    /// or the bare <c>/vol/a.txt</c> that <c>trash list</c> prints in its own <c>originalPath</c> column.</summary>
    private static VirtualPath ParsePath(string value) =>
        RemotePath.IsRemote(value) ? RemotePath.Require(value).Path : VirtualPath.Parse(value);

    private static string? NormalisePrefix(string? value) =>
        string.IsNullOrEmpty(value) ? null : (RemotePath.IsRemote(value) ? RemotePath.Require(value).Path.Value : value);
}

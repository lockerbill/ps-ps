using System.CommandLine;

namespace Psps.Cli.Commands;

/// <summary><c>psps integrity list [--partition]</c> (FS §8.2, §17): the blobs whose last verification was
/// not <c>ok</c>, as a table an operator can act on.
///
/// <para>The PATHS are the point of the table. Remediation is manual — re-upload the file — and a blob id
/// names nothing anyone can go and look at, so every reference is listed, a trashed one as the path it used
/// to have.</para></summary>
public static class IntegrityCommands
{
    /// <summary>Enough of the SHA-256 to recognise and to grep for, without a 64-character column pushing the
    /// paths off the screen.</summary>
    private const int ShaPrefix = 12;

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("integrity", "Inspect what the last scrub found (admin).");
        root.Subcommands.Add(BuildList(ctx));
        return root;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List blobs whose last verification was not ok.");
        var partitionOpt = new Option<string>("--partition") { Description = "Only this partition (name or id)." };
        var limitOpt = new Option<int?>("--limit") { Description = "Maximum rows to fetch per page." };
        cmd.Options.Add(partitionOpt);
        cmd.Options.Add(limitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var page = await client
                .ListIntegrityIssuesAsync(parseResult.GetValue(partitionOpt), null, parseResult.GetValue(limitOpt), ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, page);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"STATUS",-14} {"PARTITION",-20} {"SHA256",-12}  PATHS");
            foreach (var issue in page.Items)
            {
                var sha = issue.Sha256.Length > ShaPrefix ? issue.Sha256[..ShaPrefix] : issue.Sha256;
                ctx.Env.Out.WriteLine(
                    $"{issue.VerifyStatus,-14} {issue.Partition?.Name ?? "-",-20} {sha,-12}  {string.Join(", ", issue.Paths)}");
            }

            // A cursor left over means there is more damage than one page can show, which an operator has to
            // know before they conclude they have seen all of it.
            if (page.NextCursor is not null)
            {
                ctx.Env.Out.WriteLine("(more issues; raise --limit to see them)");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

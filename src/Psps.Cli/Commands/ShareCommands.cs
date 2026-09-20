using System.CommandLine;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using Psps.Client;

namespace Psps.Cli.Commands;

/// <summary><c>psps share create|list|revoke</c> (FS §10, §17): public, time-limited download links.
///
/// <para><c>create</c> prints the URL on stdout because that is the command's whole purpose — the one
/// sanctioned exposure of the token (FS §10). The <c>--password</c> value itself is never printed or logged;
/// only whether one was set (<c>password protected</c>).</para></summary>
public static partial class ShareCommands
{
    /// <summary>FS §10's own default: a share that is not told when to expire lives one week.</summary>
    private const string DefaultExpires = "7d";

    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("share", "Create, list and revoke public download links.");
        root.Subcommands.Add(BuildCreate(ctx));
        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildRevoke(ctx));
        return root;
    }

    private static Command BuildCreate(CliContext ctx)
    {
        var cmd = new Command("create", "Create a public, time-limited download link for one file.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var expiresOpt = new Option<string?>("--expires") { Description = $"When the link expires: 30s|45m|12h|7d or ISO-8601 (default {DefaultExpires})." };
        var expiresAtOpt = new Option<string?>("--expires-at") { Description = "RFC 3339 instant the link expires at, instead of --expires." };
        var maxDownloadsOpt = new Option<int?>("--max-downloads") { Description = "Revoke automatically after this many downloads." };
        var passwordOpt = new Option<string?>("--password") { Description = "Require this password to download." };
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(expiresOpt);
        cmd.Options.Add(expiresAtOpt);
        cmd.Options.Add(maxDownloadsOpt);
        cmd.Options.Add(passwordOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var path = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var expiresRaw = parseResult.GetValue(expiresOpt);
            var expiresAtRaw = parseResult.GetValue(expiresAtOpt);

            if (!string.IsNullOrEmpty(expiresRaw) && !string.IsNullOrEmpty(expiresAtRaw))
            {
                throw new CliUsageException("pass either --expires or --expires-at, not both.");
            }

            TimeSpan? expiresIn = null;
            DateTimeOffset? expiresAt = null;
            if (!string.IsNullOrEmpty(expiresAtRaw))
            {
                expiresAt = ParseExpiresAt(expiresAtRaw);
            }
            else
            {
                expiresIn = ParseExpires(expiresRaw ?? DefaultExpires);
            }

            var client = ctx.CreateClient(parseResult);
            var created = await client
                .CreateShareAsync(
                    path.Path.Value,
                    expiresIn,
                    expiresAt,
                    parseResult.GetValue(maxDownloadsOpt),
                    parseResult.GetValue(passwordOpt),
                    ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, created);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine(created.Url);
            ctx.Env.Out.WriteLine($"expires {Output.FormatMtime(created.ExpiresAt)} UTC");
            if (created.MaxDownloads is { } max)
            {
                ctx.Env.Out.WriteLine($"max downloads {max.ToString(CultureInfo.InvariantCulture)}");
            }

            if (created.HasPassword)
            {
                ctx.Env.Out.WriteLine("password protected");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List share links, newest first.");
        var cursorOpt = new Option<string?>("--cursor") { Description = "Continue a previous page." };
        var limitOpt = new Option<int?>("--limit") { Description = "Maximum entries to return." };
        cmd.Options.Add(cursorOpt);
        cmd.Options.Add(limitOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var page = await client
                .ListSharesAsync(parseResult.GetValue(cursorOpt), parseResult.GetValue(limitOpt), ct)
                .ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, page);
                return ExitCodes.Ok;
            }

            // 31, not 24: a share id is "sh_" plus a 26-character ULID (29), so a narrower column pushed
            // every real row's remaining columns out of line with the header.
            ctx.Env.Out.WriteLine($"{"ID",-31}{"STATE",-10}{"PATH",-40}{"DOWNLOADS",-11}{"EXPIRES",-17}CREATED");
            foreach (var share in page.Items)
            {
                var downloads = share.MaxDownloads is { } max
                    ? $"{share.Downloads}/{max}"
                    : share.Downloads.ToString(CultureInfo.InvariantCulture);

                ctx.Env.Out.WriteLine(
                    $"{share.Id,-31}{share.State,-10}{share.Path ?? "(dangling)",-40}{downloads,-11}{Output.FormatMtime(share.ExpiresAt),-17}{Output.FormatMtime(share.CreatedAt)}");
            }

            if (!string.IsNullOrEmpty(page.NextCursor))
            {
                ctx.Env.Out.WriteLine($"(more: --cursor {page.NextCursor})");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildRevoke(CliContext ctx)
    {
        var cmd = new Command("revoke", "Revoke a share link.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var id = parseResult.GetValue(idArg)!;
            var client = ctx.CreateClient(parseResult);
            var share = await client.RevokeShareAsync(id, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, share);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"revoked {id}");
            return ExitCodes.Ok;
        });

        return cmd;
    }

    /// <summary><c>--expires</c>: the shorthand <c>30s</c>/<c>45m</c>/<c>12h</c>/<c>7d</c>, or an ISO-8601
    /// duration (<c>P7D</c>, <c>PT30M</c>) for anything the shorthand cannot say.
    ///
    /// <para>The whole body is guarded, not just the ISO-8601 branch: <c>99999999999d</c> matches the
    /// shorthand and then overflows the parse — and a smaller but still absurd number overflows the
    /// <c>TimeSpan.From*</c> that follows it. Both are the user mistyping a duration, which is exit 2 with
    /// an explanation, not exit 1 with a raw .NET message.</para></summary>
    private static TimeSpan ParseExpires(string value)
    {
        try
        {
            var shorthand = ShorthandPattern().Match(value);
            if (shorthand.Success)
            {
                var amount = int.Parse(shorthand.Groups[1].Value, CultureInfo.InvariantCulture);
                return shorthand.Groups[2].Value switch
                {
                    "s" => TimeSpan.FromSeconds(amount),
                    "m" => TimeSpan.FromMinutes(amount),
                    "h" => TimeSpan.FromHours(amount),
                    "d" => TimeSpan.FromDays(amount),
                    _ => throw new CliUsageException($"'{value}' is not a valid duration (e.g. 30s, 45m, 12h, 7d, or P7D)."),
                };
            }

            return XmlConvert.ToTimeSpan(value);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            throw new CliUsageException($"'{value}' is not a valid duration (e.g. 30s, 45m, 12h, 7d, or P7D).");
        }
    }

    private static DateTimeOffset ParseExpiresAt(string value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var instant)
            ? instant
            : throw new CliUsageException($"'{value}' is not a valid RFC 3339 timestamp.");

    [GeneratedRegex(@"^(\d+)([smhd])$")]
    private static partial Regex ShorthandPattern();
}

using System.CommandLine;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Psps.Client;
using Psps.Core.Placement;

namespace Psps.Cli.Commands;

/// <summary><c>psps rules list|export|import|edit|test</c> (FS §5.3, §5.6, §17). Rules are edited as YAML
/// (<see cref="RulesYaml"/>) rather than one field at a time, matching how the server stores and validates them
/// (whole-list replace, contracts.md "Rules API").</summary>
public static class RulesCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("rules", "Manage placement rules.");
        root.Subcommands.Add(BuildList(ctx));
        root.Subcommands.Add(BuildExport(ctx));
        root.Subcommands.Add(BuildImport(ctx));
        root.Subcommands.Add(BuildEdit(ctx));
        root.Subcommands.Add(BuildTest(ctx));

        return root;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List placement rules.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var rules = await client.GetRulesAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, rules);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"#",-3} {"NAME",-20} {"ENABLED",-8} {"MATCH",-34} {"TARGETS",-24} FALLBACK");
            foreach (var r in rules.Rules)
            {
                ctx.Env.Out.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"{r.Ordinal,-3} {r.Name,-20} {(r.Enabled ? "yes" : "no"),-8} {MatchSummary(r.Match),-34} {TargetsSummary(r.Targets),-24} {r.Fallback}"));
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildExport(CliContext ctx)
    {
        var cmd = new Command("export", "Export placement rules as YAML.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var rules = await client.GetRulesAsync(ct).ConfigureAwait(false);
            ctx.Env.Out.Write(RulesYaml.Export(rules.Rules));

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildImport(CliContext ctx)
    {
        var cmd = new Command("import", "Import placement rules from a YAML file.");
        var fileArg = new Argument<string>("file");
        cmd.Arguments.Add(fileArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var path = parseResult.GetValue(fileArg)!;
            var text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);

            var rules = RulesYaml.Parse(text);
            var client = ctx.CreateClient(parseResult);

            try
            {
                var updated = await client.PutRulesAsync(new RuleSetModel(rules), ct).ConfigureAwait(false);
                ctx.Env.Out.WriteLine($"imported {updated.Rules.Count.ToString(CultureInfo.InvariantCulture)} rule(s).");
                return ExitCodes.Ok;
            }
            catch (PspsApiException ex) when (ex.Code == "RuleValidation")
            {
                WriteProblems(ctx.Env, ex);
                return ExitCodes.Usage;
            }
        });

        return cmd;
    }

    private static Command BuildEdit(CliContext ctx)
    {
        var cmd = new Command("edit", "Edit placement rules with $EDITOR, validating before saving.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var current = await client.GetRulesAsync(ct).ConfigureAwait(false);
            var tempFile = Path.Combine(Path.GetTempPath(), $"psps-rules-{Guid.NewGuid():N}.yaml");
            await File.WriteAllTextAsync(tempFile, RulesYaml.Export(current.Rules), ct).ConfigureAwait(false);

            try
            {
                while (true)
                {
                    var launcher = ctx.Env.EditorLauncher ?? LaunchDefaultEditorAsync;
                    var editorExit = await launcher(tempFile).ConfigureAwait(false);
                    if (editorExit != 0)
                    {
                        throw new CliUsageException($"editor exited with code {editorExit.ToString(CultureInfo.InvariantCulture)}.");
                    }

                    var edited = await File.ReadAllTextAsync(tempFile, ct).ConfigureAwait(false);

                    IReadOnlyList<string>? problems = null;
                    try
                    {
                        var rules = RulesYaml.Parse(edited);
                        var updated = await client.PutRulesAsync(new RuleSetModel(rules), ct).ConfigureAwait(false);
                        ctx.Env.Out.WriteLine($"imported {updated.Rules.Count.ToString(CultureInfo.InvariantCulture)} rule(s).");
                        return ExitCodes.Ok;
                    }
                    catch (CliUsageException ex)
                    {
                        problems = [ex.Message];
                    }
                    catch (PspsApiException ex) when (ex.Code == "RuleValidation")
                    {
                        problems = ExtractProblems(ex);
                    }

                    foreach (var problem in problems)
                    {
                        ctx.Env.Err.WriteLine(problem);
                    }

                    if (!ctx.Env.IsInteractive)
                    {
                        return ExitCodes.Usage;
                    }

                    ctx.Env.Out.Write("Edit again? [Y/n] ");
                    var answer = (await ctx.Env.In.ReadLineAsync().ConfigureAwait(false))?.Trim();

                    // Ruling (M2.4 fix round 1): EOF (null — ReadLineAsync hit the end of input) or an empty
                    // line stop, same as an explicit "n"/"no"; only "y"/"yes" loops back to the editor. The
                    // previous behaviour treated EOF as "yes", which spins forever against a closed/empty
                    // stream instead of ever reaching the exit-2 the caller needs to see.
                    var editAgain = string.Equals(answer, "y", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(answer, "yes", StringComparison.OrdinalIgnoreCase);

                    if (!editAgain)
                    {
                        return ExitCodes.Usage;
                    }
                }
            }
            finally
            {
                File.Delete(tempFile);
            }
        });

        return cmd;
    }

    private static Command BuildTest(CliContext ctx)
    {
        var cmd = new Command("test", "Dry-run placement for a path without uploading anything.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        var sizeOpt = new Option<string?>("--size") { Description = "Size: bytes, or an IEC size like 5GiB." };
        cmd.Arguments.Add(pathArg);
        cmd.Options.Add(sizeOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);

            long? size = null;
            var sizeText = parseResult.GetValue(sizeOpt);
            if (sizeText is not null)
            {
                if (!ByteSize.TryParse(sizeText, out var bytes))
                {
                    throw new CliUsageException($"invalid size '{sizeText}' (expected bytes or an IEC size like 5GiB).");
                }

                size = bytes;
            }

            var client = ctx.CreateClient(parseResult);
            var result = await client.EvaluateAsync(remote.Path.Value, size, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, result);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"matched rule: {(result.MatchedRule is { } rule ? rule.Name : "(default)")}");
            ctx.Env.Out.WriteLine($"{"NAME",-20} FREE");
            foreach (var candidate in result.Candidates)
            {
                ctx.Env.Out.WriteLine($"{candidate.Partition.Name,-20} {Output.FormatOptionalSize(candidate.FreeBytes)}");
            }

            foreach (var rejected in result.Rejected)
            {
                ctx.Env.Out.WriteLine($"{rejected.Partition.Name,-20} {rejected.Reason}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static string MatchSummary(RuleMatchModel match)
    {
        var parts = new List<string>();
        if (match.PathPrefix is { } prefix)
        {
            parts.Add($"prefix={prefix}");
        }

        if (match.PathGlob is { } glob)
        {
            parts.Add($"glob={glob}");
        }

        if (match.Extensions is { Count: > 0 } extensions)
        {
            parts.Add($"ext={string.Join(',', extensions)}");
        }

        if (match.MinSize is { } min)
        {
            parts.Add($"min={min.ToString(CultureInfo.InvariantCulture)}");
        }

        if (match.MaxSize is { } max)
        {
            parts.Add($"max={max.ToString(CultureInfo.InvariantCulture)}");
        }

        return parts.Count == 0 ? "(any)" : string.Join(' ', parts);
    }

    private static string TargetsSummary(IReadOnlyList<RuleTargetModel> targets) =>
        targets.Count == 0 ? "(none)" : string.Join(", ", targets.Select(t => t.Partition ?? "#" + t.Tag));

    private static void WriteProblems(CliEnvironment env, PspsApiException ex)
    {
        foreach (var problem in ExtractProblems(ex))
        {
            env.Err.WriteLine(problem);
        }
    }

    private static IReadOnlyList<string> ExtractProblems(PspsApiException ex)
    {
        if (ex.Details is { } details && details.TryGetProperty("problems", out var problemsElement) && problemsElement.ValueKind == JsonValueKind.Array)
        {
            return [.. problemsElement.EnumerateArray().Select(p => p.GetString() ?? "")];
        }

        return [ex.Message];
    }

    /// <summary>Launches <c>$EDITOR</c>/<c>%EDITOR%</c> (fallback <c>notepad</c> on Windows, <c>vi</c>
    /// elsewhere) on <paramref name="tempFile"/> and waits for it to exit. Only reached in production —
    /// <see cref="CliEnvironment.EditorLauncher"/> is always set in tests. <c>EDITOR</c> may carry arguments
    /// (e.g. <c>"code --wait"</c>); <see cref="EditorCommandLine.Split"/> splits it into the executable and its
    /// arguments so <see cref="Process.Start(ProcessStartInfo)"/> — which has no shell to do that splitting
    /// itself — launches the right thing. A launch failure is reported as a plain (uncaught-by-name) exception
    /// so it falls through to <c>Program.RunAsync</c>'s generic <c>catch (Exception ex)</c>, which prints
    /// <c>error: {ex.Message}</c> and exits 1 — not <see cref="CliUsageException"/>'s exit 2, since this is not
    /// a usage mistake in the rules the user typed.</summary>
    private static async Task<int> LaunchDefaultEditorAsync(string tempFile)
    {
        var editor = Environment.GetEnvironmentVariable("EDITOR");
        if (string.IsNullOrEmpty(editor))
        {
            editor = OperatingSystem.IsWindows() ? "notepad" : "vi";
        }

        var (fileName, arguments) = EditorCommandLine.Split(editor);

        var startInfo = new ProcessStartInfo { FileName = fileName, UseShellExecute = false };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        startInfo.ArgumentList.Add(tempFile);

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new InvalidOperationException("the process did not start.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            throw new InvalidOperationException($"cannot start editor '{fileName}': {ex.Message}", ex);
        }

        using (process)
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode;
        }
    }
}

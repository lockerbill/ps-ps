using System.CommandLine;
using System.Globalization;

namespace Psps.Cli.Commands;

public static class StatusCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("status", "Show totals and per-partition status.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var status = await client.GetStatusAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, status);
                return ExitCodes.Ok;
            }

            var w = ctx.Env.Out;
            w.WriteLine($"version: {status.Version}");
            w.WriteLine(string.Create(
                CultureInfo.InvariantCulture,
                $"capacity: {status.Totals.CapacityBytes}  used: {status.Totals.UsedBytes}  free: {Output.FormatOptionalSize(status.Totals.FreeBytes)}  partitions: {status.Totals.Partitions}"));
            w.WriteLine();
            w.WriteLine($"{"NAME",-20} {"PROVIDER",-10} {"STATE",-10} {"USED",14} {"CAPACITY",14}  HEALTH");
            foreach (var p in status.Partitions)
            {
                w.WriteLine($"{p.Name,-20} {p.Provider,-10} {p.State,-10} {p.UsedBytes,14} {Output.FormatOptionalSize(p.CapacityBytes),14}  {(p.Health.Ok ? "ok" : "error: " + p.Health.Error)}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

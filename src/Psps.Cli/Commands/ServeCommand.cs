using System.CommandLine;
using Psps.Server;

namespace Psps.Cli.Commands;

public static class ServeCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var serve = new Command("serve", "Run the server.");
        var dataDir = new Option<string>("--data-dir") { Description = "Data directory (index, master key, part buffer).", DefaultValueFactory = _ => "/data" };
        var listen = new Option<string>("--listen") { Description = "Listen URL (default: the server.listen setting, else http://0.0.0.0:8080).", DefaultValueFactory = _ => "http://0.0.0.0:8080" };
        serve.Options.Add(dataDir);
        serve.Options.Add(listen);
        serve.SetAction((parseResult, ct) =>
        {
            // --urls is only passed when --listen was actually typed: passing the option's DEFAULT value as
            // --urls would outrank the `server.listen` setting from appsettings.json/environment and make
            // that setting impossible to use (FS §18 precedence). `Implicit` is true exactly when the value
            // came from the DefaultValueFactory rather than the command line.
            var listenExplicit = parseResult.GetResult(listen)?.Implicit == false;
            string[] args = listenExplicit
                ? ["--dataDir", parseResult.GetValue(dataDir)!, "--urls", parseResult.GetValue(listen)!]
                : ["--dataDir", parseResult.GetValue(dataDir)!];

            return PspsServer.RunAsync(args, ct);
        });

        return serve;
    }
}

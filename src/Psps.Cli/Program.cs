using System.CommandLine;
using Psps.Server;

namespace Psps.Cli;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        var root = new RootCommand("ps-ps - Personal Storage Proxy Server");

        var serve = new Command("serve", "Run the server.");
        var dataDir = new Option<string>("--data-dir") { Description = "Data directory (index, master key, part buffer).", DefaultValueFactory = _ => "/data" };
        var listen = new Option<string>("--listen") { Description = "Listen URL.", DefaultValueFactory = _ => "http://0.0.0.0:8080" };
        serve.Options.Add(dataDir);
        serve.Options.Add(listen);
        serve.SetAction((parseResult, ct) => PspsServer.RunAsync(
            ["--dataDir", parseResult.GetValue(dataDir)!, "--urls", parseResult.GetValue(listen)!], ct));
        root.Subcommands.Add(serve);

        return await root.Parse(args).InvokeAsync().ConfigureAwait(false);
    }
}

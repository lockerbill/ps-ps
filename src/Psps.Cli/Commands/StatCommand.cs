using System.CommandLine;
using System.Globalization;

namespace Psps.Cli.Commands;

public static class StatCommand
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var cmd = new Command("stat", "Show metadata for a path.");
        var pathArg = new Argument<string>("path") { Description = "Remote path (ps:/...)." };
        cmd.Arguments.Add(pathArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var remote = RemotePath.Require(parseResult.GetValue(pathArg)!);
            var client = ctx.CreateClient(parseResult);
            var node = await client.StatAsync(remote.Path.Value, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, node);
                return ExitCodes.Ok;
            }

            var w = ctx.Env.Out;
            w.WriteLine($"path: {node.Path}");
            w.WriteLine($"name: {node.Name}");
            w.WriteLine($"kind: {node.Kind}");
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"size: {node.Size}"));
            w.WriteLine($"sha256: {node.Sha256 ?? "-"}");
            w.WriteLine($"md5: {node.Md5 ?? "-"}");
            w.WriteLine($"etag: {node.Etag ?? "-"}");
            w.WriteLine($"contentType: {node.ContentType ?? "-"}");
            w.WriteLine($"createdAt: {node.CreatedAt:O}");
            w.WriteLine($"modifiedAt: {node.ModifiedAt:O}");
            w.WriteLine($"partition: {node.Partition?.Name ?? "-"}");
            w.WriteLine($"blobId: {node.BlobId ?? "-"}");
            w.WriteLine($"canonical: {(node.Canonical ? "true" : "false")}");
            w.WriteLine(string.Create(CultureInfo.InvariantCulture, $"refCount: {node.RefCount}"));
            w.WriteLine($"integrity: {node.Integrity}");
            w.WriteLine($"state: {node.State}");

            return ExitCodes.Ok;
        });

        return cmd;
    }
}

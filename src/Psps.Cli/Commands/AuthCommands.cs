using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Psps.Client;
using Psps.Core.Domain;
using Psps.Core.Services;
using Psps.Core.Time;
using Psps.Index;

namespace Psps.Cli.Commands;

/// <summary><c>psps auth key create|list|revoke</c> (FS §12.1, §12.3) and <c>psps auth s3
/// create|list|revoke</c> (FS §12.2). <c>key create --data-dir</c> (or env
/// <c>PSPS_DATADIR</c> when no server is configured) is the bootstrap path: it opens the index directly
/// instead of calling the API, so the very first admin key can be minted with only filesystem access.</summary>
public static class AuthCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("auth", "Manage authentication.");
        var key = new Command("key", "Manage API keys.");
        key.Subcommands.Add(BuildCreate(ctx));
        key.Subcommands.Add(BuildList(ctx));
        key.Subcommands.Add(BuildRevoke(ctx));
        root.Subcommands.Add(key);

        var s3 = new Command("s3", "Manage S3 credentials.");
        s3.Subcommands.Add(BuildS3Create(ctx));
        s3.Subcommands.Add(BuildS3List(ctx));
        s3.Subcommands.Add(BuildS3Revoke(ctx));
        root.Subcommands.Add(s3);

        return root;
    }

    private static Command BuildCreate(CliContext ctx)
    {
        var cmd = new Command("create", "Create an API key.");
        var nameOpt = new Option<string>("--name") { Description = "Key name.", Required = true };
        var scopeOpt = new Option<string>("--scope") { Description = "ro, rw or admin.", Required = true };
        var dataDirOpt = new Option<string?>("--data-dir") { Description = "Bootstrap: create the key by opening the index directly, without a running server." };
        cmd.Options.Add(nameOpt);
        cmd.Options.Add(scopeOpt);
        cmd.Options.Add(dataDirOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var name = parseResult.GetValue(nameOpt)!;
            var scopeText = parseResult.GetValue(scopeOpt)!;

            var dataDir = parseResult.GetValue(dataDirOpt);
            if (dataDir is null && TryResolveServer(ctx, parseResult) is null &&
                ctx.Env.EnvironmentVariables.TryGetValue("PSPS_DATADIR", out var envDataDir) && !string.IsNullOrEmpty(envDataDir))
            {
                dataDir = envDataDir;
            }

            CreatedKeyModel created;
            if (dataDir is not null)
            {
                created = await CreateViaIndexAsync(dataDir, name, scopeText, ct).ConfigureAwait(false);
            }
            else
            {
                var client = ctx.CreateClient(parseResult);
                created = await client.CreateKeyAsync(name, scopeText, ct).ConfigureAwait(false);
            }

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, created);
            }
            else
            {
                ctx.Env.Out.WriteLine($"key '{created.Key.Name}' ({created.Key.Id}, {created.Key.Scope}) created.");
                ctx.Env.Out.WriteLine($"token (shown once): {created.Token}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildList(CliContext ctx)
    {
        var cmd = new Command("list", "List API keys.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var keys = await client.ListKeysAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, keys);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"ID",-28} {"NAME",-16} {"PREFIX",-10} {"SCOPE",-6} {"CREATED",-17} {"LAST USED",-17} REVOKED");
            foreach (var k in keys)
            {
                var created = Output.FormatMtime(k.CreatedAt);
                var lastUsed = k.LastUsedAt is { } lu ? Output.FormatMtime(lu) : "-";
                var revoked = k.RevokedAt is { } r ? Output.FormatMtime(r) : "-";
                ctx.Env.Out.WriteLine($"{k.Id,-28} {k.Name,-16} {k.Prefix,-10} {k.Scope,-6} {created,-17} {lastUsed,-17} {revoked}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildRevoke(CliContext ctx)
    {
        var cmd = new Command("revoke", "Revoke an API key.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var id = parseResult.GetValue(idArg)!;
            await client.RevokeKeyAsync(id, ct).ConfigureAwait(false);
            ctx.Env.Out.WriteLine($"revoked key '{id}'.");

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildS3Create(CliContext ctx)
    {
        var cmd = new Command("create", "Create an S3 credential.");
        var nameOpt = new Option<string>("--name") { Description = "Credential name.", Required = true };
        var scopeOpt = new Option<string>("--scope") { Description = "ro or rw.", Required = true };
        cmd.Options.Add(nameOpt);
        cmd.Options.Add(scopeOpt);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var name = parseResult.GetValue(nameOpt)!;
            var scopeText = parseResult.GetValue(scopeOpt)!;

            var client = ctx.CreateClient(parseResult);
            var created = await client.CreateS3CredentialAsync(name, scopeText, ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, created);
            }
            else
            {
                ctx.Env.Out.WriteLine($"s3 credential '{created.Credential.Name}' ({created.Credential.Id}, {created.Credential.Scope}) created.");
                ctx.Env.Out.WriteLine($"Access key id: {created.Credential.AccessKeyId}");
                ctx.Env.Out.WriteLine($"Secret access key: {created.SecretAccessKey}");
                ctx.Env.Out.WriteLine("Store the secret now; it is not shown again.");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildS3List(CliContext ctx)
    {
        var cmd = new Command("list", "List S3 credentials.");
        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var credentials = await client.ListS3CredentialsAsync(ct).ConfigureAwait(false);

            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, credentials);
                return ExitCodes.Ok;
            }

            ctx.Env.Out.WriteLine($"{"ID",-28} {"NAME",-16} {"ACCESS KEY ID",-22} {"SCOPE",-6} {"CREATED",-17} {"LAST USED",-17} REVOKED");
            foreach (var c in credentials)
            {
                var created = Output.FormatMtime(c.CreatedAt);
                var lastUsed = c.LastUsedAt is { } lu ? Output.FormatMtime(lu) : "-";
                var revoked = c.RevokedAt is { } r ? Output.FormatMtime(r) : "-";
                ctx.Env.Out.WriteLine($"{c.Id,-28} {c.Name,-16} {c.AccessKeyId,-22} {c.Scope,-6} {created,-17} {lastUsed,-17} {revoked}");
            }

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static Command BuildS3Revoke(CliContext ctx)
    {
        var cmd = new Command("revoke", "Revoke an S3 credential.");
        var idArg = new Argument<string>("id");
        cmd.Arguments.Add(idArg);

        cmd.SetAction(async (parseResult, ct) =>
        {
            var client = ctx.CreateClient(parseResult);
            var id = parseResult.GetValue(idArg)!;
            await client.RevokeS3CredentialAsync(id, ct).ConfigureAwait(false);
            ctx.Env.Out.WriteLine($"revoked s3 credential '{id}'.");

            return ExitCodes.Ok;
        });

        return cmd;
    }

    private static string? TryResolveServer(CliContext ctx, ParseResult parseResult)
    {
        try
        {
            var server = parseResult.GetValue(ctx.Globals.Server);
            var key = parseResult.GetValue(ctx.Globals.Key);
            var profile = parseResult.GetValue(ctx.Globals.Profile);
            var (resolvedServer, _) = Connection.Resolve(ctx.Env, server, key, profile);
            return resolvedServer;
        }
        catch (CliUsageException)
        {
            return null;
        }
    }

    private static async Task<CreatedKeyModel> CreateViaIndexAsync(string dataDir, string name, string scopeText, CancellationToken ct)
    {
        if (!TryParseScope(scopeText, out var scope))
        {
            throw new CliUsageException($"'{scopeText}' is not a valid scope (expected ro, rw or admin).");
        }

        var services = new ServiceCollection();
        services.AddPspsIndex(dataDir);
        services.AddSingleton<IClock, SystemClock>();
        services.AddScoped<ApiKeyService>();

        await using var provider = services.BuildServiceProvider();
        await IndexInitializer.MigrateAsync(provider, ct).ConfigureAwait(false);

        await using var scopeContainer = provider.CreateAsyncScope();
        var apiKeyService = scopeContainer.ServiceProvider.GetRequiredService<ApiKeyService>();
        var created = await apiKeyService.CreateAsync(name, scope, ct).ConfigureAwait(false);

        var model = new ApiKeyModel(created.Key.Id, created.Key.Name, created.Key.Prefix, scopeText, created.Key.CreatedAt, created.Key.LastUsedAt, created.Key.RevokedAt);
        return new CreatedKeyModel(model, created.Token);
    }

    private static bool TryParseScope(string text, out ApiScope scope)
    {
        switch (text)
        {
            case "ro":
                scope = ApiScope.Ro;
                return true;
            case "rw":
                scope = ApiScope.Rw;
                return true;
            case "admin":
                scope = ApiScope.Admin;
                return true;
            default:
                scope = default;
                return false;
        }
    }
}

using System.CommandLine;

namespace Psps.Cli.Commands;

/// <summary><c>psps profile set-server|set-key|use|list</c> (FS §17) — manages
/// <c>~/.config/psps/profiles.toml</c> directly; never talks to a server.</summary>
public static class ProfileCommands
{
    public static Command Build(CliContext ctx)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var root = new Command("profile", "Manage client connection profiles.");

        // The global --profile option (root, Recursive = true) is already in scope on every subcommand here,
        // so "which profile to modify" reuses it rather than defining a second, colliding --profile option.
        var setServer = new Command("set-server", "Set the server URL for a profile.");
        var serverArg = new Argument<string>("url");
        setServer.Arguments.Add(serverArg);
        setServer.SetAction((parseResult, _) =>
        {
            var file = Profiles.Load(ctx.Env.ProfilesPath);
            var name = ResolveName(file, parseResult.GetValue(ctx.Globals.Profile));
            var entry = GetOrCreate(file, name);
            entry.Server = parseResult.GetValue(serverArg);
            file.Current ??= name;
            Profiles.Save(ctx.Env.ProfilesPath, file);
            ctx.Env.Out.WriteLine($"profile '{name}': server set.");
            return Task.FromResult(ExitCodes.Ok);
        });

        var setKey = new Command("set-key", "Set the API key for a profile.");
        var keyArg = new Argument<string>("key");
        setKey.Arguments.Add(keyArg);
        setKey.SetAction((parseResult, _) =>
        {
            var file = Profiles.Load(ctx.Env.ProfilesPath);
            var name = ResolveName(file, parseResult.GetValue(ctx.Globals.Profile));
            var entry = GetOrCreate(file, name);
            entry.Key = parseResult.GetValue(keyArg);
            file.Current ??= name;
            Profiles.Save(ctx.Env.ProfilesPath, file);
            ctx.Env.Out.WriteLine($"profile '{name}': key set.");
            return Task.FromResult(ExitCodes.Ok);
        });

        var use = new Command("use", "Set the active profile.");
        var useArg = new Argument<string>("name");
        use.Arguments.Add(useArg);
        use.SetAction((parseResult, _) =>
        {
            var file = Profiles.Load(ctx.Env.ProfilesPath);
            var name = parseResult.GetValue(useArg)!;
            file.Current = name;
            GetOrCreate(file, name);
            Profiles.Save(ctx.Env.ProfilesPath, file);
            ctx.Env.Out.WriteLine($"active profile: {name}");
            return Task.FromResult(ExitCodes.Ok);
        });

        var list = new Command("list", "List profiles.");
        list.SetAction((parseResult, _) =>
        {
            var file = Profiles.Load(ctx.Env.ProfilesPath);
            if (ctx.IsJson(parseResult))
            {
                Output.WriteJson(ctx.Env.Out, new
                {
                    current = file.Current,
                    profiles = file.Profiles.ToDictionary(p => p.Key, p => new { server = p.Value.Server, hasKey = p.Value.Key is not null }),
                });
                return Task.FromResult(ExitCodes.Ok);
            }

            foreach (var pair in file.Profiles.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                var marker = string.Equals(pair.Key, file.Current, StringComparison.Ordinal) ? "*" : " ";
                ctx.Env.Out.WriteLine($"{marker} {pair.Key,-16} {pair.Value.Server ?? "-"}");
            }

            return Task.FromResult(ExitCodes.Ok);
        });

        root.Subcommands.Add(setServer);
        root.Subcommands.Add(setKey);
        root.Subcommands.Add(use);
        root.Subcommands.Add(list);
        return root;
    }

    private static string ResolveName(ProfilesFile file, string? explicitName) =>
        explicitName ?? file.Current ?? "default";

    private static ProfileEntry GetOrCreate(ProfilesFile file, string name)
    {
        if (!file.Profiles.TryGetValue(name, out var entry))
        {
            entry = new ProfileEntry();
            file.Profiles[name] = entry;
        }

        return entry;
    }
}

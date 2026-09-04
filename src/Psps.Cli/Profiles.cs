using System.Text;

namespace Psps.Cli;

/// <summary>One <c>[profiles.&lt;name&gt;]</c> table.</summary>
public sealed class ProfileEntry
{
    public string? Server { get; set; }

    public string? Key { get; set; }
}

/// <summary>The parsed contents of a <c>profiles.toml</c> file (contracts.md "CLI shapes").</summary>
public sealed class ProfilesFile
{
    public string? Current { get; set; }

    public Dictionary<string, ProfileEntry> Profiles { get; } = new(StringComparer.Ordinal);
}

/// <summary>Reader/writer for the minimal TOML subset ps-ps uses for <c>~/.config/psps/profiles.toml</c>
/// (Windows: <c>%APPDATA%\psps\profiles.toml</c>): a top-level <c>current = "name"</c> key and
/// <c>[profiles.&lt;name&gt;]</c> tables with <c>server = "..."</c> / <c>key = "..."</c> string values (quoted,
/// <c>\"</c>/<c>\\</c> escapes only). <see cref="Save"/> always rewrites the file from the in-memory model —
/// unknown keys and comments are not preserved across a save.</summary>
public static class Profiles
{
    /// <summary><c>~/.config/psps/profiles.toml</c> (<c>$XDG_CONFIG_HOME</c> or <c>~/.config</c> on
    /// Linux/macOS); <c>%APPDATA%\psps\profiles.toml</c> on Windows.</summary>
    public static string DefaultPath()
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetEnvironmentVariable("APPDATA");
            if (string.IsNullOrEmpty(appData))
            {
                appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            }

            return Path.Combine(appData, "psps", "profiles.toml");
        }

        var xdg = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        var configHome = string.IsNullOrEmpty(xdg)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
            : xdg;
        return Path.Combine(configHome, "psps", "profiles.toml");
    }

    public static ProfilesFile Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var result = new ProfilesFile();
        if (!File.Exists(path))
        {
            return result;
        }

        ProfileEntry? current = null;

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                var tableName = line[1..^1].Trim();
                const string tablePrefix = "profiles.";
                if (tableName.StartsWith(tablePrefix, StringComparison.Ordinal))
                {
                    var name = Unquote(tableName[tablePrefix.Length..].Trim());
                    current = new ProfileEntry();
                    result.Profiles[name] = current;
                }
                else
                {
                    current = null; // an unrecognised table: its keys are ignored below (current stays null)
                }

                continue;
            }

            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (eq < 0)
            {
                continue; // malformed line: ignored, per binding decisions ("keep it simple")
            }

            var key = line[..eq].Trim();
            var value = Unquote(line[(eq + 1)..].Trim());

            if (current is null)
            {
                if (key == "current")
                {
                    result.Current = value;
                }

                continue;
            }

            switch (key)
            {
                case "server":
                    current.Server = value;
                    break;
                case "key":
                    current.Key = value;
                    break;
                default:
                    break; // unknown key: ignored
            }
        }

        return result;
    }

    public static void Save(string path, ProfilesFile file)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(file);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(dir);
            }
            else
            {
                // 0700: only the owner can list or enter the directory holding the (0600) profiles file.
                Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }

        var sb = new StringBuilder();
        if (file.Current is not null)
        {
            sb.Append("current = ").Append(Quote(file.Current)).Append('\n');
        }

        foreach (var pair in file.Profiles.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            sb.Append('\n').Append("[profiles.").Append(QuoteTableKey(pair.Key)).Append(']').Append('\n');
            if (pair.Value.Server is not null)
            {
                sb.Append("server = ").Append(Quote(pair.Value.Server)).Append('\n');
            }

            if (pair.Value.Key is not null)
            {
                sb.Append("key = ").Append(Quote(pair.Value.Key)).Append('\n');
            }
        }

        // Write to a sibling temp file in the same directory first (so the rename below is same-filesystem,
        // hence atomic), chmod *that* file on Unix, and only then rename it over the real path — a reader (or
        // a crash) can never observe a partially-written file, nor a window where the profiles file
        // (containing a plaintext API key) briefly exists at the platform's default, non-0600 permissions.
        var tempPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllText(tempPath, sb.ToString());

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(tempPath, path, overwrite: true);
    }

    private static string Quote(string value)
    {
        var escaped = value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    /// <summary>A bare TOML key needs no quotes only when every character is <c>[A-Za-z0-9_-]</c> — anything
    /// else (spaces, dots, unicode, ...) must be quoted or the emitted <c>[profiles.&lt;name&gt;]</c> line
    /// would not round-trip through <see cref="Load"/> (dots in particular would be read back as a nested
    /// table path). <see cref="Load"/> already unquotes table names unconditionally, so no read-side change is
    /// needed.</summary>
    private static string QuoteTableKey(string name)
    {
        foreach (var ch in name)
        {
            if (!(char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-'))
            {
                return Quote(name);
            }
        }

        return name;
    }

    private static string Unquote(string value)
    {
        if (value.Length < 2 || value[0] != '"' || value[^1] != '"')
        {
            return value;
        }

        var inner = value[1..^1];
        var sb = new StringBuilder(inner.Length);
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '\\' && i + 1 < inner.Length && inner[i + 1] is '"' or '\\')
            {
                sb.Append(inner[i + 1]);
                i++;
            }
            else
            {
                sb.Append(inner[i]);
            }
        }

        return sb.ToString();
    }
}

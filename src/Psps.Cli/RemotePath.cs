using Psps.Core.Paths;

namespace Psps.Cli;

/// <summary>A CLI path written <c>ps:/photos/x</c> (contracts.md "CLI shapes"); <c>ps:</c> alone or <c>ps:/</c>
/// means the virtual root. Anything not starting with the <c>ps:</c> prefix is a local filesystem path.</summary>
public readonly record struct RemotePath(VirtualPath Path)
{
    private const string Prefix = "ps:";

    /// <summary>True when <paramref name="value"/> starts with the <c>ps:</c> prefix (regardless of whether
    /// the rest parses as a valid <see cref="VirtualPath"/>).</summary>
    public static bool IsRemote(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.StartsWith(Prefix, StringComparison.Ordinal);
    }

    public static bool TryParse(string value, out RemotePath result, out string? error)
    {
        ArgumentNullException.ThrowIfNull(value);

        if (!value.StartsWith(Prefix, StringComparison.Ordinal))
        {
            result = default;
            error = $"not a remote path (expected a 'ps:' prefix): '{value}'";
            return false;
        }

        var rest = value[Prefix.Length..];
        if (rest.Length == 0)
        {
            result = new RemotePath(VirtualPath.Root);
            error = null;
            return true;
        }

        if (rest[0] != '/')
        {
            result = default;
            error = $"invalid remote path '{value}': expected 'ps:/...' or 'ps:'";
            return false;
        }

        if (!VirtualPath.TryParse(rest, out var vp, out var reason))
        {
            result = default;
            error = $"invalid remote path '{value}': {reason}";
            return false;
        }

        result = new RemotePath(vp);
        error = null;
        return true;
    }

    public static RemotePath Parse(string value)
    {
        if (!TryParse(value, out var result, out var error))
        {
            throw new FormatException(error);
        }

        return result;
    }

    /// <summary>Parses <paramref name="value"/> as a remote path or throws <see cref="CliUsageException"/>
    /// (exit code 2) — the form every command that requires a remote argument uses.</summary>
    public static RemotePath Require(string value)
    {
        if (!TryParse(value, out var result, out var error))
        {
            throw new CliUsageException(error!);
        }

        return result;
    }
}

using System.Text;

namespace Psps.Cli;

/// <summary>Splits an <c>EDITOR</c>/<c>%EDITOR%</c> value like <c>"code --wait"</c> or
/// <c>"\"C:\Program Files\x\ed.exe\" -n"</c> into an executable name and its arguments, so
/// <see cref="System.Diagnostics.ProcessStartInfo"/> can launch it directly (M2 task 4 fix round 1: passing the
/// raw <c>EDITOR</c> value straight through as <c>FileName</c> fails for any editor that takes flags — there is
/// no shell in between to split them). A double-quoted span is kept as one token with its quotes stripped;
/// everything else splits on whitespace.</summary>
public static class EditorCommandLine
{
    /// <summary>Throws <see cref="ArgumentException"/> when <paramref name="commandLine"/> is blank or
    /// whitespace-only (nothing to launch).</summary>
    public static (string FileName, IReadOnlyList<string> Arguments) Split(string commandLine)
    {
        ArgumentNullException.ThrowIfNull(commandLine);

        var tokens = Tokenize(commandLine);
        if (tokens.Count == 0)
        {
            throw new ArgumentException("The command line is empty.", nameof(commandLine));
        }

        return (tokens[0], tokens.Skip(1).ToList());
    }

    private static List<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasToken = false;

        foreach (var c in text)
        {
            if (c == '"')
            {
                // The quote character itself is never part of the token; toggling it can start a token
                // ("" would otherwise be indistinguishable from "no token here").
                inQuotes = !inQuotes;
                hasToken = true;
                continue;
            }

            if (!inQuotes && char.IsWhiteSpace(c))
            {
                if (hasToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }

                continue;
            }

            current.Append(c);
            hasToken = true;
        }

        if (hasToken)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }
}

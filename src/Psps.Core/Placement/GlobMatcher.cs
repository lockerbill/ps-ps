using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Psps.Core.Placement;

/// <summary>Converts a placement-rule glob (FS §5.3: <c>*</c>, <c>**</c>, <c>?</c>, <c>[...]</c>) to an anchored
/// <see cref="Regex"/> and matches paths against it. Compiled regexes are cached by pattern text in a
/// <see cref="ConcurrentDictionary{TKey,TValue}"/> bounded at 1 000 entries (cleared, not evicted, once exceeded —
/// rule sets are small and re-compiling occasionally is cheap).</summary>
public static class GlobMatcher
{
    private const int MaxCacheEntries = 1000;

    // Patterns are user-authored but simple; a runaway pattern still gets a hard stop.
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromSeconds(1);

    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static Regex ToRegex(string glob)
    {
        ArgumentNullException.ThrowIfNull(glob);

        if (Cache.TryGetValue(glob, out var cached))
        {
            return cached;
        }

        if (Cache.Count >= MaxCacheEntries)
        {
            Cache.Clear();
        }

        // Compiled regexes are slow to build; these run a handful of times per upload, so skip RegexOptions.Compiled.
        var regex = new Regex(ToPattern(glob), RegexOptions.CultureInvariant, MatchTimeout);
        return Cache.GetOrAdd(glob, regex);
    }

    public static bool IsMatch(string glob, string path) => ToRegex(glob).IsMatch(path);

    private static string ToPattern(string glob)
    {
        var sb = new StringBuilder("^");
        var i = 0;

        while (i < glob.Length)
        {
            var c = glob[i];

            if (c == '*' && i + 1 < glob.Length && glob[i + 1] == '*')
            {
                if (i + 2 < glob.Length && glob[i + 2] == '/')
                {
                    // "**/" = zero or more whole path segments, including none.
                    sb.Append("(?:.*/)?");
                    i += 3;
                }
                else
                {
                    sb.Append(".*");
                    i += 2;
                }

                continue;
            }

            switch (c)
            {
                case '*':
                    sb.Append("[^/]*");
                    i++;
                    break;
                case '?':
                    sb.Append("[^/]");
                    i++;
                    break;
                case '[':
                    var close = glob.IndexOf(']', i + 1);
                    if (close < 0)
                    {
                        sb.Append(Regex.Escape("["));
                        i++;
                    }
                    else
                    {
                        sb.Append(glob, i, close - i + 1); // pass the character class through verbatim
                        i = close + 1;
                    }

                    break;
                default:
                    sb.Append(Regex.Escape(c.ToString()));
                    i++;
                    break;
            }
        }

        sb.Append('$');
        return sb.ToString();
    }
}

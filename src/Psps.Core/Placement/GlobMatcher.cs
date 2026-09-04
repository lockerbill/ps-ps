using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Psps.Core.Placement;

/// <summary>Converts a placement-rule glob (FS §5.3) to an anchored <see cref="Regex"/> and matches paths
/// against it. Compiled regexes are cached by pattern text in a <see cref="ConcurrentDictionary{TKey,TValue}"/>
/// bounded at 1 000 entries (cleared, not evicted, once exceeded — rule sets are small and re-compiling
/// occasionally is cheap).
///
/// <para>Supported syntax:</para>
/// <list type="bullet">
/// <item><c>**</c> — any number of characters, including <c>/</c> (matches any depth); <c>**/</c> additionally
/// matches zero whole path segments.</item>
/// <item><c>*</c> — any number of characters except <c>/</c> (does not cross a segment boundary).</item>
/// <item><c>?</c> — exactly one character except <c>/</c>.</item>
/// <item><c>[...]</c> — a character class, passed through to the regex engine verbatim (e.g. <c>[a-z]</c>,
/// <c>[abc]</c>). Must be terminated by a matching <c>]</c>.</item>
/// <item><c>[!...]</c> — a shell-style negated character class, translated to regex <c>[^...]</c>;
/// <c>[^...]</c> is also accepted directly (regex negation syntax). Either form must contain at least one
/// character before its closing <c>]</c> (a bare <c>[!]</c> is treated as unterminated).</item>
/// <item>Everything else — matched literally (regex metacharacters are escaped).</item>
/// </list>
/// </summary>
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
                    var negated = i + 1 < glob.Length && (glob[i + 1] == '!' || glob[i + 1] == '^');
                    var contentStart = negated ? i + 2 : i + 1;

                    // A ']' immediately after '[' (or after the negation marker) is a literal member of the
                    // class, not its terminator (shell convention) — skip it before searching for the real close.
                    var searchFrom = contentStart < glob.Length && glob[contentStart] == ']' ? contentStart + 1 : contentStart;
                    var close = glob.IndexOf(']', searchFrom);
                    if (close < 0)
                    {
                        throw new ArgumentException($"glob '{glob}': unterminated '['", nameof(glob));
                    }

                    sb.Append('[');
                    if (negated)
                    {
                        sb.Append('^');
                    }

                    sb.Append(glob, contentStart, close - contentStart); // pass the class body through verbatim
                    sb.Append(']');
                    i = close + 1;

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

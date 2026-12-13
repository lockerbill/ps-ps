using System.Globalization;
using System.Text;
using Psps.Client;
using Psps.Core.Placement;
using YamlDotNet.RepresentationModel;

namespace Psps.Cli;

/// <summary>Hand-built YAML (de)serialization for the placement rule list, matching FS §5.3 exactly: a
/// top-level sequence of maps with keys in the order <c>name, enabled, match, targets, fallback</c>, null match
/// fields omitted, sizes rendered as IEC strings (<c>5GiB</c>, <c>512MiB</c>) or a bare <c>0</c> (contracts.md
/// "Rules API"). <see cref="Export"/> writes the text directly (a library emitter's formatting choices are not
/// guaranteed to match the spec's example byte-for-byte); <see cref="Parse"/> reads it back with YamlDotNet's
/// representation model (<see cref="YamlStream"/>) so real YAML syntax — comments, alternate quoting, flow vs.
/// block style typed by a human editing the export — is accepted, while any key this shape does not define is
/// rejected by name.</summary>
public static class RulesYaml
{
    public static string Export(IReadOnlyList<RuleModel> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        var sb = new StringBuilder();
        foreach (var rule in rules)
        {
            sb.Append("- name: ").Append(Scalar(rule.Name)).Append('\n');
            sb.Append("  enabled: ").Append(rule.Enabled ? "true" : "false").Append('\n');
            AppendMatch(sb, rule.Match);
            AppendTargets(sb, rule.Targets);
            sb.Append("  fallback: ").Append(rule.Fallback).Append('\n');
        }

        return sb.ToString();
    }

    private static void AppendMatch(StringBuilder sb, RuleMatchModel match)
    {
        var fields = new List<(string Key, string Value)>();
        if (match.PathPrefix is { } prefix)
        {
            fields.Add(("pathPrefix", Scalar(prefix)));
        }

        if (match.PathGlob is { } glob)
        {
            fields.Add(("pathGlob", Scalar(glob)));
        }

        if (match.Extensions is { Count: > 0 } extensions)
        {
            fields.Add(("extensions", "[" + string.Join(", ", extensions) + "]"));
        }

        if (match.MinSize is { } min)
        {
            fields.Add(("minSize", FormatSize(min)));
        }

        if (match.MaxSize is { } max)
        {
            fields.Add(("maxSize", FormatSize(max)));
        }

        if (fields.Count == 0)
        {
            sb.Append("  match: {}\n");
            return;
        }

        sb.Append("  match:\n");
        foreach (var (key, value) in fields)
        {
            sb.Append("    ").Append(key).Append(": ").Append(value).Append('\n');
        }
    }

    private static void AppendTargets(StringBuilder sb, IReadOnlyList<RuleTargetModel> targets)
    {
        if (targets.Count == 0)
        {
            sb.Append("  targets: []\n");
            return;
        }

        sb.Append("  targets:\n");
        foreach (var target in targets)
        {
            if (target.Partition is { } partition)
            {
                sb.Append("    - partition: ").Append(Scalar(partition)).Append('\n');
            }
            else
            {
                sb.Append("    - tag: ").Append(Scalar(target.Tag!)).Append('\n');
            }
        }
    }

    /// <summary>Bare integer for zero, otherwise the largest IEC unit <paramref name="bytes"/> divides evenly
    /// (<c>5GiB</c>, <c>512MiB</c>); falls back to a plain byte count when it is not an exact multiple of any
    /// unit.</summary>
    private static string FormatSize(long bytes)
    {
        if (bytes == 0)
        {
            return "0";
        }

        (string Suffix, long Unit)[] units = [("TiB", 1L << 40), ("GiB", 1L << 30), ("MiB", 1L << 20), ("KiB", 1L << 10)];
        foreach (var (suffix, unit) in units)
        {
            if (bytes % unit == 0)
            {
                return (bytes / unit).ToString(CultureInfo.InvariantCulture) + suffix;
            }
        }

        return bytes.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly char[] SpecialChars = [':', '#', '*', '?', '[', ']', '{', '}', ',', '&', '!', '|', '>', '\'', '"', '%', '@', '`'];

    /// <summary>Double-quotes a scalar only when it needs it (leading/trailing whitespace, a YAML-significant
    /// character, or a value that would otherwise parse as a different type); everything else is written bare,
    /// matching FS §5.3's own example (<c>pathPrefix: /photos/</c> bare, <c>pathGlob: "/photos/**/*.raw"</c>
    /// quoted for its <c>*</c>).</summary>
    private static string Scalar(string value)
    {
        var needsQuote = value.Length == 0
            || value != value.Trim()
            || value.IndexOfAny(SpecialChars) >= 0
            || IsReservedWord(value)
            || LooksNumeric(value);

        return needsQuote
            ? "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : value;
    }

    private static bool IsReservedWord(string value) => value is "true" or "false" or "null" or "~" or "yes" or "no";

    private static bool LooksNumeric(string value) => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    private static readonly HashSet<string> RuleKeys = new(StringComparer.Ordinal) { "name", "enabled", "match", "targets", "fallback" };
    private static readonly HashSet<string> MatchKeys = new(StringComparer.Ordinal) { "pathPrefix", "pathGlob", "extensions", "minSize", "maxSize" };

    public static IReadOnlyList<RuleModel> Parse(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);

        var stream = new YamlStream();
        try
        {
            stream.Load(new StringReader(yaml));
        }
        catch (YamlDotNet.Core.YamlException ex)
        {
            throw new CliUsageException($"invalid YAML: {ex.Message}");
        }

        if (stream.Documents.Count == 0)
        {
            return [];
        }

        if (stream.Documents[0].RootNode is not YamlSequenceNode root)
        {
            throw new CliUsageException("rules YAML must be a top-level sequence of rules.");
        }

        var rules = new List<RuleModel>();
        foreach (var node in root.Children)
        {
            if (node is not YamlMappingNode map)
            {
                throw new CliUsageException("each rule must be a YAML mapping.");
            }

            rules.Add(ParseRule(map));
        }

        return rules;
    }

    private static RuleModel ParseRule(YamlMappingNode map)
    {
        string? name = null;
        var enabled = true;
        var match = new RuleMatchModel(null, null, null, null, null);
        var targets = new List<RuleTargetModel>();
        var fallback = "most-free";

        foreach (var (keyNode, valueNode) in map.Children)
        {
            var key = ScalarKey(keyNode);
            if (!RuleKeys.Contains(key))
            {
                throw new CliUsageException($"unknown key '{key}' in rule.");
            }

            switch (key)
            {
                case "name":
                    name = RequireScalar(valueNode, "name");
                    break;
                case "enabled":
                    enabled = ParseBool(valueNode);
                    break;
                case "match":
                    match = ParseMatch(valueNode);
                    break;
                case "targets":
                    targets = ParseTargets(valueNode);
                    break;
                case "fallback":
                    fallback = ParseFallback(valueNode);
                    break;
            }
        }

        if (name is null)
        {
            throw new CliUsageException("rule is missing required key 'name'.");
        }

        return new RuleModel(string.Empty, 0, name, enabled, match, targets, fallback);
    }

    private static RuleMatchModel ParseMatch(YamlNode node)
    {
        if (IsEmptyScalar(node))
        {
            return new RuleMatchModel(null, null, null, null, null);
        }

        if (node is not YamlMappingNode map)
        {
            throw new CliUsageException("'match' must be a mapping.");
        }

        string? pathPrefix = null;
        string? pathGlob = null;
        List<string>? extensions = null;
        long? minSize = null;
        long? maxSize = null;

        foreach (var (keyNode, valueNode) in map.Children)
        {
            var key = ScalarKey(keyNode);
            if (!MatchKeys.Contains(key))
            {
                throw new CliUsageException($"unknown key '{key}' in match.");
            }

            switch (key)
            {
                case "pathPrefix":
                    pathPrefix = RequireScalar(valueNode, "pathPrefix");
                    break;
                case "pathGlob":
                    pathGlob = RequireScalar(valueNode, "pathGlob");
                    break;
                case "extensions":
                    extensions = ParseStringList(valueNode);
                    break;
                case "minSize":
                    minSize = ParseSize(valueNode, "minSize");
                    break;
                case "maxSize":
                    maxSize = ParseSize(valueNode, "maxSize");
                    break;
            }
        }

        return new RuleMatchModel(pathPrefix, pathGlob, extensions, minSize, maxSize);
    }

    private static List<RuleTargetModel> ParseTargets(YamlNode node)
    {
        if (IsEmptyScalar(node))
        {
            return [];
        }

        if (node is not YamlSequenceNode seq)
        {
            throw new CliUsageException("'targets' must be a sequence.");
        }

        var targets = new List<RuleTargetModel>();
        foreach (var item in seq.Children)
        {
            if (item is not YamlMappingNode map || map.Children.Count != 1)
            {
                throw new CliUsageException("each target must be a mapping with exactly one of 'partition' or 'tag'.");
            }

            var entry = map.Children.First();
            var key = ScalarKey(entry.Key);
            var value = RequireScalar(entry.Value, key);

            targets.Add(key switch
            {
                "partition" => new RuleTargetModel(value, null),
                "tag" => new RuleTargetModel(null, value),
                _ => throw new CliUsageException($"unknown key '{key}' in target (expected 'partition' or 'tag')."),
            });
        }

        return targets;
    }

    private static List<string> ParseStringList(YamlNode node)
    {
        if (node is not YamlSequenceNode seq)
        {
            throw new CliUsageException("'extensions' must be a sequence.");
        }

        return [.. seq.Children.Select(c => RequireScalar(c, "extensions"))];
    }

    private static long ParseSize(YamlNode node, string field)
    {
        var text = RequireScalar(node, field);
        if (!ByteSize.TryParse(text, out var bytes))
        {
            throw new CliUsageException($"invalid size '{text}' for '{field}' (expected bytes or an IEC size like 5GiB).");
        }

        return bytes;
    }

    private static bool ParseBool(YamlNode node)
    {
        var text = RequireScalar(node, "enabled");
        return text switch
        {
            "true" => true,
            "false" => false,
            _ => throw new CliUsageException($"invalid boolean '{text}' for 'enabled' (expected true or false)."),
        };
    }

    private static string ParseFallback(YamlNode node)
    {
        var text = RequireScalar(node, "fallback");
        return text switch
        {
            "most-free" or "fail" => text,
            _ => throw new CliUsageException($"invalid fallback '{text}' (expected 'most-free' or 'fail')."),
        };
    }

    private static bool IsEmptyScalar(YamlNode node) => node is YamlScalarNode { Value: null or "" };

    private static string ScalarKey(YamlNode node) =>
        node is YamlScalarNode scalar && scalar.Value is not null
            ? scalar.Value
            : throw new CliUsageException("expected a scalar key.");

    private static string RequireScalar(YamlNode node, string field) =>
        node is YamlScalarNode { Value: { } value }
            ? value
            : throw new CliUsageException($"'{field}' must be a scalar value.");
}

using System.Text.RegularExpressions;
using FluentAssertions;

namespace Psps.Server.Tests.Docs;

/// <summary>task-9-brief.md step 3: keeps <c>docs/ACCEPTANCE.md</c> honest without re-encoding its content
/// here. Two facts, both parsed straight out of the committed Markdown rather than a hand-maintained list in
/// this file, so a table edit cannot silently drift from what actually exists:
///
/// <list type="bullet">
/// <item>every repo-relative file path the table names in backtick-quoted <c>*.cs</c>/<c>*.md</c> spans
/// exists in this checkout;</item>
/// <item>every scenario number 1 through 11 (FS §20) has at least one table row.</item>
/// </list></summary>
public sealed class AcceptanceTableTests
{
    /// <summary>A backtick-quoted, repo-relative-looking path ending in <c>.cs</c> or <c>.md</c> — deliberately
    /// narrow (no bare directory names, no code like `psps status`) so it only matches what is meant to be a
    /// path to check.</summary>
    private static readonly Regex PathSpan = new(@"`([A-Za-z0-9_./-]+\.(?:cs|md))`", RegexOptions.Compiled);

    /// <summary>A table row's first (scenario number) column: <c>| 11 | ...</c>. Deliberately anchored at the
    /// start of the line so the "Not a numbered scenario" bullet list below the table, and the column-header
    /// separator row (<c>|---|---|</c>), never match.</summary>
    private static readonly Regex ScenarioRow = new(@"^\|\s*(\d{1,2})\s*\|", RegexOptions.Compiled | RegexOptions.Multiline);

    [Fact]
    public async Task Every_path_named_in_the_table_exists()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = RepoRoot();
        var text = await File.ReadAllTextAsync(Path.Combine(repoRoot, "docs", "ACCEPTANCE.md"), ct);

        var paths = PathSpan.Matches(text).Select(m => m.Groups[1].Value).Distinct(StringComparer.Ordinal).ToList();

        paths.Should().NotBeEmpty("the table is expected to name at least one test/doc path");

        foreach (var relativePath in paths)
        {
            var fullPath = Path.Combine(repoRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
            File.Exists(fullPath).Should().BeTrue($"docs/ACCEPTANCE.md names '{relativePath}', which does not exist at {fullPath}");
        }
    }

    [Fact]
    public async Task Every_FS_20_scenario_has_a_row()
    {
        var ct = TestContext.Current.CancellationToken;
        var repoRoot = RepoRoot();
        var text = await File.ReadAllTextAsync(Path.Combine(repoRoot, "docs", "ACCEPTANCE.md"), ct);

        var scenarioNumbers = ScenarioRow.Matches(text)
            .Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToHashSet();

        for (var scenario = 1; scenario <= 11; scenario++)
        {
            scenarioNumbers.Should().Contain(scenario, $"FS §20 scenario {scenario} must have a row in docs/ACCEPTANCE.md");
        }
    }

    /// <summary>Same walk-up-to-<c>psps.sln</c> approach as <see cref="Psps.Server.Tests.VersionTests"/>'s
    /// <c>RepoRoot</c>.</summary>
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "psps.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find psps.sln above " + AppContext.BaseDirectory);
    }
}

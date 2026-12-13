using FluentAssertions;
using Psps.Cli;

namespace Psps.Server.Tests.Cli;

/// <summary>Direct <see cref="RulesYaml.Parse"/> robustness checks (task-4 fix round 1, deferred bullet):
/// export/import round trips and the "invalid YAML"/RuleValidation edit paths are already covered end-to-end
/// via <see cref="RulesCliTests"/>; these three add the cheap local-parse edge cases.</summary>
public sealed class RulesYamlTests
{
    [Fact]
    public void Parse_of_an_empty_document_returns_zero_rules()
    {
        RulesYaml.Parse("").Should().BeEmpty();
    }

    [Fact]
    public void Parse_rejects_an_unknown_key_by_name()
    {
        const string yaml = "- name: r\n  bogus: 1\n  match: {}\n  targets: []\n  fallback: most-free\n";

        var act = () => RulesYaml.Parse(yaml);

        act.Should().Throw<CliUsageException>().WithMessage("*bogus*");
    }

    [Fact]
    public void Parse_rejects_an_invalid_fallback_value()
    {
        const string yaml = "- name: r\n  match: {}\n  targets: []\n  fallback: sometimes\n";

        var act = () => RulesYaml.Parse(yaml);

        act.Should().Throw<CliUsageException>().WithMessage("*sometimes*");
    }
}

using FluentAssertions;
using Psps.Core.Abstractions.Index;

namespace Psps.Core.Tests.Abstractions;

/// <summary>The one rule a config field name must pass before it is interpolated into a <c>json_set</c>
/// path: ASCII letters, digits and <c>_</c>, at least one of them.</summary>
public sealed class ConfigFieldNameTests
{
    [Theory]
    [InlineData("refreshToken")]
    [InlineData("a_1")]
    public void A_plain_identifier_is_accepted(string field)
    {
        ConfigFieldName.IsPlainIdentifier(field).Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a.b")]
    [InlineData("a b")]
    [InlineData("$x")]
    [InlineData("é")]
    public void Anything_else_is_refused(string? field)
    {
        ConfigFieldName.IsPlainIdentifier(field).Should().BeFalse();
    }
}

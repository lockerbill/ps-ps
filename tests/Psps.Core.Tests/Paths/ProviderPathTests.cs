using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Paths;

public sealed class ProviderPathTests
{
    [Fact]
    public void Root_is_empty()
    {
        ProviderPath.Root.Value.Should().Be("");
        ProviderPath.Root.IsRoot.Should().BeTrue();
        ProviderPath.Root.Name.Should().Be("");
        ProviderPath.Root.Segments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("/a/b/", "a/b")]
    [InlineData("a/b", "a/b")]
    [InlineData("///a/b///", "a/b")]
    [InlineData("", "")]
    [InlineData("/", "")]
    public void Parse_normalises_slashes(string input, string expected)
    {
        ProviderPath.Parse(input).Value.Should().Be(expected);
    }

    [Theory]
    [InlineData("a/../b")]
    [InlineData("a//b")]
    [InlineData("a/\0/b")]
    public void Parse_rejects_invalid_segments(string input)
    {
        var act = () => ProviderPath.Parse(input);

        act.Should().Throw<InvalidPathException>();
    }

    [Fact]
    public void Name_and_Parent_reflect_last_segment()
    {
        var path = ProviderPath.Parse("a/b/c.txt");

        path.Name.Should().Be("c.txt");
        path.Parent.Value.Should().Be("a/b");
        path.Parent.Parent.Value.Should().Be("a");
        path.Parent.Parent.Parent.Should().Be(ProviderPath.Root);
    }

    [Fact]
    public void Combine_with_name_appends_a_segment()
    {
        ProviderPath.Root.Combine("a").Value.Should().Be("a");
        ProviderPath.Parse("a").Combine("b").Value.Should().Be("a/b");
    }

    [Fact]
    public void Combine_with_relative_path_appends_segments()
    {
        var left = ProviderPath.Parse("a");
        var right = ProviderPath.Parse("b/c");

        left.Combine(right).Value.Should().Be("a/b/c");
        ProviderPath.Root.Combine(right).Should().Be(right);
        left.Combine(ProviderPath.Root).Should().Be(left);
    }

    [Fact]
    public void Segments_splits_on_slash()
    {
        ProviderPath.Parse("a/b/c").Segments.Should().Equal("a", "b", "c");
        ProviderPath.Root.Segments.Should().BeEmpty();
    }

    [Fact]
    public void ToString_returns_value()
    {
        ProviderPath.Parse("a/b").ToString().Should().Be("a/b");
    }

    [Fact]
    public void Prefix_takes_the_first_n_segments()
    {
        var path = ProviderPath.Parse("a/b/c");

        path.Prefix(0).Should().Be(ProviderPath.Root);
        path.Prefix(1).Value.Should().Be("a");
        path.Prefix(2).Value.Should().Be("a/b");
        path.Prefix(3).Should().Be(path);
        ProviderPath.Root.Prefix(0).Should().Be(ProviderPath.Root);

        var act = () => path.Prefix(4);
        act.Should().Throw<ArgumentOutOfRangeException>();
        var negative = () => path.Prefix(-1);
        negative.Should().Throw<ArgumentOutOfRangeException>();
    }
}

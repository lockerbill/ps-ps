using FluentAssertions;
using Psps.Core.Placement;

namespace Psps.Core.Tests.Placement;

public sealed class GlobMatcherTests
{
    [Theory]
    [InlineData("/photos/**/*.raw", "/photos/a.raw", true)] // ** matches zero directories
    [InlineData("/photos/**/*.raw", "/photos/x/y/a.raw", true)] // ** matches nested directories
    [InlineData("/photos/**/*.raw", "/photos/a.rawx", false)] // extension must match exactly
    [InlineData("/photos/**/*.raw", "/video/a.raw", false)] // literal prefix must match
    public void DoubleStar_matches_any_depth_including_zero(string glob, string path, bool expected)
    {
        GlobMatcher.IsMatch(glob, path).Should().Be(expected);
    }

    [Theory]
    [InlineData("/a/*.txt", "/a/b.txt", true)]
    [InlineData("/a/*.txt", "/a/b/c.txt", false)] // * does not cross '/'
    [InlineData("/a/*.txt", "/a/.txt", true)] // * may match zero characters
    public void SingleStar_does_not_cross_segment_boundary(string glob, string path, bool expected)
    {
        GlobMatcher.IsMatch(glob, path).Should().Be(expected);
    }

    [Theory]
    [InlineData("/a/?.txt", "/a/b.txt", true)]
    [InlineData("/a/?.txt", "/a/bb.txt", false)]
    [InlineData("/a/?.txt", "/a/b/.txt", false)] // ? does not cross '/'
    public void QuestionMark_matches_exactly_one_character(string glob, string path, bool expected)
    {
        GlobMatcher.IsMatch(glob, path).Should().Be(expected);
    }

    [Theory]
    [InlineData("/a/[ab].txt", "/a/a.txt", true)]
    [InlineData("/a/[ab].txt", "/a/b.txt", true)]
    [InlineData("/a/[ab].txt", "/a/c.txt", false)]
    public void CharacterClass_is_passed_through(string glob, string path, bool expected)
    {
        GlobMatcher.IsMatch(glob, path).Should().Be(expected);
    }

    [Theory]
    [InlineData("[!a]", "b", true)]
    [InlineData("[!a]", "a", false)]
    [InlineData("[^a]", "b", true)]
    [InlineData("[^a]", "a", false)]
    public void Bracket_negation_supports_shell_bang_and_regex_caret(string glob, string path, bool expected)
    {
        GlobMatcher.IsMatch(glob, path).Should().Be(expected);
    }

    [Fact]
    public void ToRegex_throws_on_unterminated_bracket()
    {
        var act = () => GlobMatcher.ToRegex("[abc");

        act.Should().Throw<ArgumentException>()
            .Which.Message.Should().Contain("[abc").And.Contain("unterminated '['");
    }

    [Fact]
    public void ToRegex_throws_on_empty_negation()
    {
        var act = () => GlobMatcher.ToRegex("[!]");

        act.Should().Throw<ArgumentException>()
            .Which.Message.Should().Contain("unterminated '['");
    }

    [Fact]
    public void Terminated_bracket_class_still_matches()
    {
        GlobMatcher.IsMatch("[abc]", "a").Should().BeTrue();
        GlobMatcher.IsMatch("[abc]", "d").Should().BeFalse();
    }

    [Fact]
    public void Literal_dot_is_escaped_not_treated_as_wildcard()
    {
        GlobMatcher.IsMatch("/a/b.txt", "/a/bXtxt").Should().BeFalse();
        GlobMatcher.IsMatch("/a/b.txt", "/a/b.txt").Should().BeTrue();
    }

    [Fact]
    public void ToRegex_is_anchored()
    {
        GlobMatcher.IsMatch("/a/*.txt", "/a/b.txt.bak").Should().BeFalse(); // trailing content after the match is rejected
        GlobMatcher.IsMatch("/a/*.txt", "prefix/a/b.txt").Should().BeFalse(); // leading content before the match is rejected
    }

    [Fact]
    public void Cache_clears_once_it_exceeds_the_size_cap()
    {
        const string probe = "/cache-probe/*.dat";
        var before = GlobMatcher.ToRegex(probe);

        for (var i = 0; i < 1500; i++)
        {
            GlobMatcher.ToRegex($"/cache-fill-{i}/**/*.tmp");
        }

        var after = GlobMatcher.ToRegex(probe);

        after.Should().NotBeSameAs(before, "the cache must have cleared and recompiled the pattern at least once");
    }
}

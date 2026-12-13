using System.Text;
using FluentAssertions;
using Psps.Core.Errors;
using Psps.Core.Paths;

namespace Psps.Core.Tests.Paths;

public sealed class VirtualPathTests
{
    [Fact]
    public void Root_has_expected_shape()
    {
        var root = VirtualPath.Root;

        root.IsRoot.Should().BeTrue();
        root.IsVolume.Should().BeFalse();
        root.Value.Should().Be("/");
        root.Name.Should().Be("");
        root.Volume.Should().BeNull();
        root.Segments.Should().BeEmpty();
        root.Depth.Should().Be(0);
        root.Parent.Should().Be(root);
        root.ToString().Should().Be("/");
    }

    [Fact]
    public void Parse_root_slash_returns_root()
    {
        VirtualPath.Parse("/").Should().Be(VirtualPath.Root);
    }

    [Fact]
    public void Parse_volume_path_has_depth_one()
    {
        var path = VirtualPath.Parse("/photos");

        path.IsRoot.Should().BeFalse();
        path.IsVolume.Should().BeTrue();
        path.Value.Should().Be("/photos");
        path.Name.Should().Be("photos");
        path.Volume.Should().Be("photos");
        path.Depth.Should().Be(1);
        path.Segments.Should().Equal("photos");
        path.Parent.Should().Be(VirtualPath.Root);
    }

    [Fact]
    public void Parse_normalises_to_NFC()
    {
        const string decomposed = "/photos/é"; // e + combining acute accent
        const string precomposed = "/photos/é"; // precomposed é

        var parsed = VirtualPath.Parse(decomposed);

        parsed.Value.Should().Be(precomposed);
        parsed.Name.Should().Be("é");
    }

    [Fact]
    public void Parse_strips_trailing_slash()
    {
        VirtualPath.Parse("/photos/").Value.Should().Be("/photos");
    }

    [Theory]
    [InlineData("//")]
    [InlineData("/photos/../b")]
    [InlineData("/photos/./b")]
    [InlineData("/photos/ b")]
    [InlineData("/photos/b /")]
    [InlineData("/photos/bc")]
    [InlineData("/photos/.psps-trash")]
    [InlineData("/.psps-trash/a")]
    public void Parse_rejects_invalid_paths(string input)
    {
        var act = () => VirtualPath.Parse(input);

        act.Should().Throw<InvalidPathException>();
    }

    [Fact]
    public void Parse_rejects_path_over_1024_bytes()
    {
        var segment = new string('b', 200);
        var path = "/vol" + string.Concat(Enumerable.Repeat("/" + segment, 6));
        Encoding.UTF8.GetByteCount(path).Should().BeGreaterThan(PathRules.MaxPathBytes);

        var act = () => VirtualPath.Parse(path);

        act.Should().Throw<InvalidPathException>().Which.Reason.Should().Be("TooLong");
    }

    [Fact]
    public void Parse_rejects_name_over_255_bytes()
    {
        var path = "/vol/" + new string('a', 256);

        var act = () => VirtualPath.Parse(path);

        act.Should().Throw<InvalidPathException>().Which.Reason.Should().Be("TooLong");
    }

    [Theory]
    [InlineData("/v1")]
    [InlineData("/Photos")]
    [InlineData("/ab")]
    [InlineData("/192.168.0.1")]
    [InlineData("/a..b")]
    [InlineData("/-abc")]
    public void Parse_rejects_invalid_volume_names(string input)
    {
        var act = () => VirtualPath.Parse(input);

        act.Should().Throw<InvalidPathException>();
    }

    [Fact]
    public void Parse_rejects_64_char_volume_name()
    {
        var name = new string('a', 64);

        var act = () => VirtualPath.Parse("/" + name);

        act.Should().Throw<InvalidPathException>();
    }

    [Fact]
    public void TryParse_returns_false_with_reason_for_invalid_path()
    {
        var ok = VirtualPath.TryParse("/photos/../b", out var result, out var error);

        ok.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
        result.Should().Be(default(VirtualPath));
    }

    [Fact]
    public void TryParse_returns_true_for_valid_path()
    {
        var ok = VirtualPath.TryParse("/photos/x", out var result, out var error);

        ok.Should().BeTrue();
        error.Should().BeNull();
        result.Value.Should().Be("/photos/x");
    }

    [Fact]
    public void Append_adds_a_validated_segment()
    {
        var path = VirtualPath.Parse("/photos").Append("x.txt");

        path.Value.Should().Be("/photos/x.txt");
        path.Name.Should().Be("x.txt");
        path.Depth.Should().Be(2);
    }

    [Fact]
    public void Append_on_root_validates_as_a_volume_name()
    {
        var act = () => VirtualPath.Root.Append("Bad Name!");

        act.Should().Throw<InvalidPathException>();
    }

    [Fact]
    public void Append_on_root_accepts_a_valid_volume_name()
    {
        var path = VirtualPath.Root.Append("photos");

        path.Should().Be(VirtualPath.Parse("/photos"));
    }

    [Fact]
    public void Parent_of_volume_is_root()
    {
        VirtualPath.Parse("/photos").Parent.Should().Be(VirtualPath.Root);
    }

    [Fact]
    public void Parent_of_nested_path_drops_last_segment()
    {
        VirtualPath.Parse("/photos/2024/a.jpg").Parent.Should().Be(VirtualPath.Parse("/photos/2024"));
    }

    [Fact]
    public void IsAncestorOf_is_strict()
    {
        var root = VirtualPath.Root;
        var volume = VirtualPath.Parse("/photos");
        var file = VirtualPath.Parse("/photos/a.jpg");

        root.IsAncestorOf(volume).Should().BeTrue();
        volume.IsAncestorOf(file).Should().BeTrue();
        root.IsAncestorOf(root).Should().BeFalse();
        file.IsAncestorOf(file).Should().BeFalse();
        file.IsAncestorOf(volume).Should().BeFalse();
    }

    [Fact]
    public void ToProviderPath_drops_leading_slash()
    {
        VirtualPath.Parse("/photos/a/b.txt").ToProviderPath().Value.Should().Be("photos/a/b.txt");
    }

    [Fact]
    public void ToProviderPath_of_root_is_provider_root()
    {
        VirtualPath.Root.ToProviderPath().Should().Be(ProviderPath.Root);
    }

    [Fact]
    public void Equality_is_based_on_value()
    {
        VirtualPath.Parse("/photos/a").Should().Be(VirtualPath.Parse("/photos/a"));
        VirtualPath.Parse("/photos/a").Should().NotBe(VirtualPath.Parse("/photos/b"));
        (VirtualPath.Parse("/photos/a") == VirtualPath.Parse("/photos/a")).Should().BeTrue();
    }
}

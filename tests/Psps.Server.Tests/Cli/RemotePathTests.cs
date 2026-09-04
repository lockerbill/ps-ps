using FluentAssertions;
using Psps.Cli;

namespace Psps.Server.Tests.Cli;

public sealed class RemotePathTests
{
    [Fact]
    public void TryParse_recognises_a_remote_path()
    {
        // Volume (first) segments follow the S3 bucket-name rule (ADR-0010): >= 3 chars, lowercase — "photos"
        // and "b" together exercise both a volume and a regular child segment.
        RemotePath.TryParse("ps:/photos/b", out var result, out var error).Should().BeTrue();
        error.Should().BeNull();
        result.Path.Value.Should().Be("/photos/b");
    }

    [Fact]
    public void TryParse_recognises_a_local_path()
    {
        RemotePath.TryParse("./x", out _, out var error).Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Fact]
    public void TryParse_treats_bare_ps_colon_as_root()
    {
        RemotePath.TryParse("ps:", out var result, out var error).Should().BeTrue();
        error.Should().BeNull();
        result.Path.IsRoot.Should().BeTrue();
    }

    [Fact]
    public void TryParse_treats_ps_colon_slash_as_root()
    {
        RemotePath.TryParse("ps:/", out var result, out var error).Should().BeTrue();
        error.Should().BeNull();
        result.Path.IsRoot.Should().BeTrue();
    }

    [Fact]
    public void TryParse_rejects_a_ps_prefixed_path_without_a_leading_slash()
    {
        RemotePath.TryParse("ps:x", out _, out var error).Should().BeFalse();
        error.Should().NotBeNull();
    }

    [Fact]
    public void IsRemote_matches_the_prefix_only()
    {
        RemotePath.IsRemote("ps:/a").Should().BeTrue();
        RemotePath.IsRemote("ps:").Should().BeTrue();
        RemotePath.IsRemote("/local/abs").Should().BeFalse();
        RemotePath.IsRemote("relative").Should().BeFalse();
    }

    [Fact]
    public void Require_throws_CliUsageException_for_an_invalid_path()
    {
        var act = () => RemotePath.Require("ps:x");
        act.Should().Throw<CliUsageException>();
    }

    [Fact]
    public void Require_returns_the_parsed_remote_path()
    {
        var result = RemotePath.Require("ps:/photos/2025");
        result.Path.Value.Should().Be("/photos/2025");
    }
}

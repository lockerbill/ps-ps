using FluentAssertions;

namespace Psps.S3Conformance;

/// <summary>The plumbing the conformance tests lean on, checked without Docker and without a server: the
/// path translation that lets one test script run either in a container or from a local binary, and the
/// tool-to-image mapping. These carry no <c>Category=Conformance</c> trait deliberately — they are ordinary
/// unit tests, and they keep this assembly from reporting "zero tests ran" in the main CI test step, which
/// the test platform treats as a failure.</summary>
public sealed class ToolRunnerTests
{
    [Fact]
    public void A_data_rooted_argument_becomes_a_host_path_and_everything_else_is_left_alone()
    {
        var workDir = Path.Combine("C:", "work");

        DataPaths.ToHost("/data", workDir).Should().Be(workDir);
        DataPaths.ToHost("/data/src", workDir).Should().Be(Path.Combine(workDir, "src"));
        DataPaths.ToHost("/data/src/sub/a.bin", workDir)
            .Should().Be(Path.Combine(workDir, "src", "sub", "a.bin"));

        // A remote, a flag and a lookalike prefix are arguments, not paths.
        DataPaths.ToHost("ps:photos", workDir).Should().Be("ps:photos");
        DataPaths.ToHost("--create-empty-src-dirs", workDir).Should().Be("--create-empty-src-dirs");
        DataPaths.ToHost("/database/x", workDir).Should().Be("/database/x");
    }

    [Fact]
    public void Each_tool_names_its_binary_and_its_image()
    {
        ToolRunners.ExecutableName(ConformanceTool.Rclone).Should().Be("rclone");
        ToolRunners.ExecutableName(ConformanceTool.AwsCli).Should().Be("aws");
        ToolRunners.Image(ConformanceTool.Rclone).Should().Be("rclone/rclone:latest");
        ToolRunners.Image(ConformanceTool.AwsCli).Should().Be("amazon/aws-cli:latest");
    }

    [Fact]
    public void A_binary_that_is_not_installed_is_not_found_on_the_path()
    {
        ToolRunners.FindOnPath("psps-no-such-tool-3f2a1c").Should().BeNull();
    }
}

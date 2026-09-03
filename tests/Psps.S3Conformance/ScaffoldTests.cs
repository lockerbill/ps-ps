using FluentAssertions;

namespace Psps.S3Conformance;

public sealed class ScaffoldTests
{
    [Fact]
    public void Project_is_wired_into_the_test_run()
    {
        typeof(ScaffoldTests).Assembly.GetName().Name.Should().Be("Psps.S3Conformance");
    }
}

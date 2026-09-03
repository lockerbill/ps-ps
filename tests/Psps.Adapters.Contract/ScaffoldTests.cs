using FluentAssertions;

namespace Psps.Adapters.Contract;

public sealed class ScaffoldTests
{
    [Fact]
    public void Project_is_wired_into_the_test_run()
    {
        typeof(ScaffoldTests).Assembly.GetName().Name.Should().Be("Psps.Adapters.Contract");
    }
}

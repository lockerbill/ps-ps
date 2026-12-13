using FluentAssertions;
using Psps.Cli;

namespace Psps.Server.Tests.Cli;

/// <summary><see cref="EditorCommandLine.Split"/> (task-4 fix round 1): splitting an <c>EDITOR</c> value into
/// an executable and its arguments so <c>psps rules edit</c> can launch editors that take flags.</summary>
public sealed class EditorCommandLineTests
{
    [Fact]
    public void Splits_a_bare_command_with_one_flag()
    {
        var (fileName, arguments) = EditorCommandLine.Split("code --wait");
        fileName.Should().Be("code");
        arguments.Should().Equal("--wait");
    }

    [Fact]
    public void Splits_a_quoted_path_with_spaces_followed_by_a_flag()
    {
        var (fileName, arguments) = EditorCommandLine.Split("\"C:\\Program Files\\x\\ed.exe\" -n");
        fileName.Should().Be(@"C:\Program Files\x\ed.exe");
        arguments.Should().Equal("-n");
    }

    [Fact]
    public void A_bare_command_with_no_arguments_has_an_empty_argument_list()
    {
        var (fileName, arguments) = EditorCommandLine.Split("vim");
        fileName.Should().Be("vim");
        arguments.Should().BeEmpty();
    }

    [Fact]
    public void Multiple_flags_and_extra_whitespace_are_each_their_own_argument()
    {
        var (fileName, arguments) = EditorCommandLine.Split("  code  --wait   --new-window  ");
        fileName.Should().Be("code");
        arguments.Should().Equal("--wait", "--new-window");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Blank_input_throws(string commandLine)
    {
        var act = () => EditorCommandLine.Split(commandLine);
        act.Should().Throw<ArgumentException>();
    }
}

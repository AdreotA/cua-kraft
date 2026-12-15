using Kraft;
using Xunit;

namespace Kraft.Tests;

public class ConsoleInputTests
{
    [Theory]
    [InlineData('\r', 0x0D, '\r', false)]
    [InlineData('\n', 0x0D, '\r', false)]
    [InlineData('\t', 0x09, '\t', false)]
    [InlineData('y', 0, 'y', true)]
    public void ConsoleKeyMapsControlCharacters(char c, int vk, char ch, bool scan)
    {
        Assert.Equal(((ushort)vk, ch, scan), Decide.ConsoleKey(c));
    }

    [Fact]
    public void PickConsoleClientChoosesSingleOrNamedPid()
    {
        var one = new List<(int, string)> { (10, "setup.exe") };
        var two = new List<(int, string)> { (10, "pwsh.exe"), (20, "cmd.exe") };
        Assert.Equal((10, (string)null), Decide.PickConsoleClient(one, null));
        Assert.Equal((0, "ambiguous"), Decide.PickConsoleClient(two, null));
        Assert.Equal((20, (string)null), Decide.PickConsoleClient(two, 20));
        Assert.Equal((0, "bad_pid"), Decide.PickConsoleClient(two, 30));
        Assert.Equal((0, "no_client"), Decide.PickConsoleClient(new List<(int, string)>(), null));
    }

    [Fact]
    public void ConsoleHostsAndClasses()
    {
        Assert.True(Decide.IsConsoleHostProcess("OpenConsole.exe"));
        Assert.True(Decide.IsConsoleHostProcess("conhost.exe"));
        Assert.False(Decide.IsConsoleHostProcess("pwsh.exe"));
        Assert.True(Decide.IsConsoleClass("ConsoleWindowClass"));
        Assert.True(Decide.IsConsoleClass("CASCADIA_HOSTING_WINDOW_CLASS"));
        Assert.False(Decide.IsConsoleClass("Notepad"));
    }

    [Fact]
    public void ConsoleTailKeepsLastNonEmptyLines()
    {
        var tail = Decide.ConsoleTail(new[] { "a  ", "", "b", "   ", "c", "d" }, 3);
        Assert.Equal(new[] { "b", "c", "d" }, tail);
    }
}

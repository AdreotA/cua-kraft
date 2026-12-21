using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Local stdio mode (kraft.exe mcp): runs unprivileged as the calling user.
public class LocalModeTests
{
    static readonly Dictionary<string, string> Files = new(StringComparer.OrdinalIgnoreCase)
    {
        ["notepad.exe"] = @"C:\Windows\System32\notepad.exe",
        ["mmc.exe"] = @"C:\Windows\System32\mmc.exe",
        ["certmgr.msc"] = @"C:\Windows\System32\certmgr.msc",
        ["explorer.exe"] = @"C:\Windows\explorer.exe",
    };

    static string Find(string n) => Files.TryGetValue(n, out var f) ? f : null;

    static string[] Launch(string name, params string[] allowed)
    {
        var set = new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase);
        return Decide.SystemLaunch(name, Find, set.Contains, out _);
    }

    [Fact]
    public void AllowedSystemProgramStartsByFileName() =>
        Assert.Equal(new[] { @"C:\Windows\System32\notepad.exe" }, Launch("notepad.exe", "notepad.exe"));

    [Fact]
    public void ProgramOfTheWindowsFolderIsFound() =>
        Assert.Equal(new[] { @"C:\Windows\explorer.exe" }, Launch("explorer.exe", "explorer.exe"));

    [Fact]
    public void SnapInStartsThroughMmcWhenMmcIsAllowed() =>
        Assert.Equal(new[] { @"C:\Windows\System32\mmc.exe", @"C:\Windows\System32\certmgr.msc" }, Launch("certmgr.msc", "mmc.exe"));

    [Fact]
    public void NotAllowedProgramDoesNotStart()
    {
        Assert.Null(Launch("notepad.exe"));
        Assert.Null(Launch("certmgr.msc", "certmgr.msc"));
    }

    [Theory]
    [InlineData(@"..\notepad.exe")]
    [InlineData(@"C:\Windows\System32\notepad.exe")]
    [InlineData("sub/notepad.exe")]
    [InlineData("*.exe")]
    [InlineData("notepad")]
    [InlineData("script.ps1")]
    [InlineData("")]
    public void OnlyBareExeOrMscNamesAreAccepted(string name) => Assert.Null(Launch(name, name, "mmc.exe", "notepad.exe"));

    [Fact]
    public void MissingFileGivesAReason()
    {
        Assert.Null(Decide.SystemLaunch("tool.exe", Find, _ => true, out var why));
        Assert.Contains("system folders", why);
    }

    // an unprivileged agent cannot read the token of an elevated process of its own user: that process is foreign
    [Fact]
    public void UnreadableTokenIsForeignForAnUnprivilegedAgent() =>
        Assert.True(DecideWins.IsForeign(true, DecideWins.TokenUnreadable, 0x2000));

    // the elevated agent keeps its earlier behaviour (no claim from an unreadable token)
    [Fact]
    public void UnreadableTokenIsNotForeignForTheElevatedAgent() =>
        Assert.False(DecideWins.IsForeign(true, DecideWins.TokenUnreadable, 0x3000));

    [Fact]
    public void ElevatedTargetIsForeignForAnUnprivilegedAgent() =>
        Assert.True(DecideWins.IsForeign(true, 0x3000, 0x2000));

    [Fact]
    public void UipiMessageNamesTheWayOutForTheUnprivilegedAgent()
    {
        Assert.Contains("runs unprivileged", DecideWins.ForeignMessage("setup.exe", false));
        Assert.Contains("Run as administrator", DecideWins.ForeignHint(false));
        Assert.Contains("SYSTEM", DecideWins.ForeignMessage("setup.exe", true));
    }

    // passthrough from the unprivileged agent: cua-driver at the agent's own level is enough
    [Fact]
    public void UpstreamAtTheAgentsLevelIsAcceptedInLocalMode()
    {
        const string exe = @"C:\Tools\cua-driver.exe", me = "S-1-5-21-1-2-3-1001";
        Assert.Null(Decide.UpstreamServer(exe, exe, true, me, me, 0x2000, Decide.Signature.Valid, false, requiredIntegrity: 0x2000));
        Assert.Contains("lower integrity", Decide.UpstreamServer(exe, exe, true, me, me, 0x1000, Decide.Signature.Valid, false, requiredIntegrity: 0x2000));
        // an elevated cua-driver is unreadable for the unprivileged agent: say so instead of "integrity 0xFFFFFFFE"
        Assert.Contains("cannot be read", Decide.UpstreamServer(exe, exe, true, me, me, DecideWins.TokenUnreadable, Decide.Signature.Valid, false, requiredIntegrity: 0x2000));
        Assert.Contains("not running elevated", Decide.UpstreamServer(exe, exe, true, me, me, 0x2000, Decide.Signature.Valid, false));
    }
}

public class JsonRpcCountTests
{
    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}", 1)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":\"a\",\"error\":{\"code\":-32601,\"message\":\"x\"}}", 1)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"text\":\"\\\"id\\\"\"}}", 0)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":7,\"method\":\"roots/list\"}", 0)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":-32700,\"message\":\"parse\"}}", 0)]
    [InlineData("not json \"id\"", 0)]
    [InlineData("[{\"id\":1,\"result\":{}},{\"id\":2,\"error\":{}},{\"method\":\"x\"}]", 2)]
    [InlineData("{\"id\":1,\"id\":2,\"result\":{}}", 0)]
    public void ResponsesAreCountedByStructureNotByText(string line, int expected) =>
        Assert.Equal(expected, Decide.JsonRpcCount(line, response: true));

    [Theory]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{}}", 1)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}", 0)]
    [InlineData("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{}}", 0)]
    [InlineData("[{\"id\":1,\"method\":\"a\"},{\"id\":2,\"method\":\"b\"},{\"method\":\"c\"}]", 2)]
    [InlineData("", 0)]
    public void RequestsNeedMethodAndId(string line, int expected) =>
        Assert.Equal(expected, Decide.JsonRpcCount(line, response: false));
}

public class ListViewClassTests
{
    [Theory]
    [InlineData("SysListView32", true)]
    [InlineData("WindowsForms10.SysListView32.app.0.141b42a_r6_ad1", true)]
    [InlineData("WindowsForms10.SysListView32", false)]
    [InlineData("SysListView", false)]
    [InlineData("syslistview32", false)]
    [InlineData(null, false)]
    public void WinFormsListViewIsANativeListView(string cls, bool expected) => Assert.Equal(expected, Decide.IsListViewClass(cls));
}

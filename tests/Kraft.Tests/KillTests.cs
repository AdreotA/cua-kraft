using Kraft;
using Xunit;

namespace Kraft.Tests;

/// kill only ever ends the process launch started, never another one that got its pid after it ended.
public class KillTests
{
    static readonly DateTime T0 = new(2026, 12, 10, 9, 0, 0);

    [Fact]
    public void SameProcessIsKilled() =>
        Assert.Equal(Decide.KillVerdict.Kill, Decide.Kill(handleHeld: true, exited: false, T0, T0));

    [Fact]
    public void ExitedProcessIsNotKilled() =>
        Assert.Equal(Decide.KillVerdict.Exited, Decide.Kill(true, exited: true, T0, T0));

    [Fact]
    public void OtherStartTimeMeansReusedPid() =>
        Assert.Equal(Decide.KillVerdict.Exited, Decide.Kill(true, false, T0, T0.AddSeconds(5)));

    // The gap: start time unreadable at launch and no handle kept open. The pid may belong to another process
    // by now; the old code killed it anyway.
    [Fact]
    public void UnknownStartTimeWithoutHandleIsRefused() =>
        Assert.Equal(Decide.KillVerdict.Refuse, Decide.Kill(handleHeld: false, exited: false, DateTime.MinValue, T0));

    // With the handle from launch still open Windows cannot hand the pid to another process: killing through
    // that handle is safe even when the start time could not be read.
    [Fact]
    public void UnknownStartTimeWithHandleIsKilled() =>
        Assert.Equal(Decide.KillVerdict.Kill, Decide.Kill(true, false, DateTime.MinValue, DateTime.MinValue));
}

/// kraft-start.exe (replaces start-agent.vbs): the same variables are stripped as before.
public class StarterTests
{
    [Theory]
    [InlineData("CORECLR_ENABLE_PROFILING")]
    [InlineData("COR_PROFILER")]
    [InlineData("COMPLUS_ZapDisable")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("dotnet_DiagnosticPorts")]
    public void RuntimeVariablesAreStripped(string name) => Assert.True(Decide.StripRuntimeVar(name));

    [Theory]
    [InlineData("PATH")]
    [InlineData("USERPROFILE")]
    [InlineData("CORE_X")]
    [InlineData("MY_DOTNET_THING")]
    public void OtherVariablesStay(string name) => Assert.False(Decide.StripRuntimeVar(name));
}

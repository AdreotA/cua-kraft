using Xunit;

namespace Kraft.Tests;

/// Decisions behind the findings of 2026-12-14 (0.9.3).
public class FindingsDec14Tests
{
    // element with only the ExpandCollapse pattern: expanded -> collapse, everything else -> expand
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void InvokeSwitchesLikeAClick(int state, bool collapse) => Assert.Equal(collapse, Decide.InvokeCollapses(state));

    [Fact]
    public void CooldownEndsOnlyWhenCallReturnedAndProgramAnswers()
    {
        Assert.True(Decide.EndCooldown(false, () => true));
        Assert.False(Decide.EndCooldown(false, () => false));
        Assert.False(Decide.EndCooldown(true, () => throw new Exception("no UIA call while the old one still runs")));
    }

    [Fact]
    public void PathOfANamedLaunchEntry()
    {
        var l = new Dictionary<string, string[]> { ["setup"] = new[] { @"D:\app\setup.exe" }, ["web"] = new[] { @"C:\b\edge.exe", "http://localhost/" } };
        Assert.Equal("setup", Decide.LaunchNameFor(l, @"d:\APP\Setup.exe"));
        Assert.Null(Decide.LaunchNameFor(l, @"C:\b\edge.exe"));     // the name stands for program plus arguments
        Assert.Null(Decide.LaunchNameFor(l, @"D:\app\other.exe"));
    }

    [Theory]
    [InlineData("ctrl,a", null, true)]
    [InlineData("Ctrl,A", "background", true)]
    [InlineData("ctrl,a", "foreground", false)]
    [InlineData("home", null, false)]
    [InlineData("a,b", null, false)]
    public void PostedKeyCombination(string keys, string mode, bool posted) => Assert.Equal(posted, Decide.PostedChord(keys.Split(','), mode));

    // dialog: up to 200 controls; lists, trees and web elements keep the limit; a higher limit stays
    [Theory]
    [InlineData("Window", true, 40, 200)]
    [InlineData("Pane", true, 40, 200)]
    [InlineData("List", true, 40, 40)]
    [InlineData("Tree", true, 40, 40)]
    [InlineData("Group", false, 40, 40)]
    [InlineData("Window", true, 400, 400)]
    public void ChildrenPerNode(string role, bool hwnd, int max, int want) => Assert.Equal(want, Decide.DefaultKids(role, hwnd, max));

    static List<(string, string)> R(params string[] t) => t.Select(x => (x.Split(':')[0], x.Split(':')[1])).ToList();

    [Fact]
    public void VirtualizedRowsAreJoinedByOverlap()
    {
        var rows = R("1:a", "2:b", "3:c");
        Assert.Equal(2, Decide.MergeRows(rows, R("2:b", "3:c", "4:d", "5:e"), out var gap));
        Assert.False(gap);
        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, rows.Select(r => r.Item2));
        Assert.Equal(0, Decide.MergeRows(rows, R("4:d", "5:e"), out gap));            // nothing moved
        Assert.Equal(1, Decide.MergeRows(rows, R("1:d", "2:e", "3:f"), out gap));     // recycled elements: by text
        Assert.Equal(2, Decide.MergeRows(rows, R("8:x", "9:y"), out gap));
        Assert.True(gap);
    }

    [Fact]
    public void RowsWithEqualTextAreNotSwallowed()
    {
        var rows = R("1:bot", "2:bot", "3:bot");
        Assert.Equal(2, Decide.MergeRows(rows, R("3:bot", "4:bot", "5:bot"), out var gap));
        Assert.False(gap);
        Assert.Equal(5, rows.Count);
    }
}

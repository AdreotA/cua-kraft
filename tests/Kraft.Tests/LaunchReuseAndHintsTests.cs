using Xunit;

namespace Kraft.Tests;

public class LaunchReuseAndHintsTests
{
    static Decide.LaunchExistingCand Win(
        string proc = "app.exe",
        string image = @"C:\Program Files\Demo\app.exe",
        bool allowed = true,
        bool isMenu = false,
        bool foreign = false,
        bool owned = false,
        bool titled = true) => new(allowed, isMenu, foreign, owned, titled, proc, image);

    [Fact]
    public void LaunchPickExistingReturnsSingleMatchByFullImage()
    {
        var cands = new[]
        {
            Win(proc: "other.exe", image: @"C:\Tools\other.exe"),
            Win(proc: "app.exe", image: @"c:\program files\demo\APP.EXE"),
        };
        Assert.Equal(1, Decide.LaunchPickExisting(cands, @"C:\Program Files\Demo\app.exe", "app.exe"));
    }

    [Fact]
    public void LaunchPickExistingDistinguishesSameNameInDifferentFoldersWhenImagesKnown()
    {
        var cands = new[]
        {
            Win(proc: "app.exe", image: @"C:\Other\app.exe"),
            Win(proc: "app.exe", image: @"C:\Program Files\Demo\app.exe"),
        };
        Assert.Equal(1, Decide.LaunchPickExisting(cands, @"C:\Program Files\Demo\app.exe", "app.exe"));
        Assert.Equal(-1, Decide.LaunchPickExisting(new[] { cands[0] }, @"C:\Program Files\Demo\app.exe", "app.exe"));
    }

    [Fact]
    public void LaunchPickExistingFallsBackToProcessNameWhenImageMissing()
    {
        var cands = new[]
        {
            Win(proc: "tool.exe", image: null),
        };
        Assert.Equal(0, Decide.LaunchPickExisting(cands, @"C:\Bin\tool.exe", "TOOL.EXE"));
        Assert.Equal(0, Decide.LaunchPickExisting(cands, null, "tool.exe"));
    }

    [Fact]
    public void LaunchPickExistingReturnsAmbiguousForMultipleMatches()
    {
        var cands = new[]
        {
            Win(proc: "app.exe", image: @"C:\Program Files\Demo\app.exe"),
            Win(proc: "app.exe", image: @"C:\Program Files\Demo\app.exe"),
        };
        Assert.Equal(-2, Decide.LaunchPickExisting(cands, @"C:\Program Files\Demo\app.exe", "app.exe"));
        Assert.Equal(new[] { 0, 1 }, Decide.LaunchExistingMatches(cands, @"C:\Program Files\Demo\app.exe", "app.exe"));
    }

    [Fact]
    public void LaunchPickExistingIgnoresDisallowedMenuForeignOwnedAndUntitled()
    {
        var cands = new[]
        {
            Win(allowed: false),
            Win(isMenu: true),
            Win(foreign: true),
            Win(owned: true),
            Win(titled: false),
        };
        Assert.Equal(-1, Decide.LaunchPickExisting(cands, @"C:\Program Files\Demo\app.exe", "app.exe"));
    }

    [Theory]
    [InlineData(false, null, 5000, false)]
    [InlineData(false, 100L, 5000, false)]
    [InlineData(true, null, 5000, false)]
    [InlineData(true, 1000L, 2500, false)]
    [InlineData(true, 1000L, 2999, false)]
    [InlineData(true, 1000L, 3000, true)]
    [InlineData(true, 1000L, 6000, true)]
    public void LaunchExitGraceElapsedChecksExitTimestamp(bool exited, long? exitedAt, long now, bool expected)
        => Assert.Equal(expected, Decide.LaunchExitGraceElapsed(exited, exitedAt, now, graceMs: 2000));

    [Fact]
    public void RankNearMatchesFindsAidMatchAndPrefersSameRole()
    {
        var items = new[]
        {
            new Decide.NearElem(0, "Pane", "Container", "RunButton"),
            new Decide.NearElem(1, "Button", "\u21ba  Rerun Checks", "runbutton"),
            new Decide.NearElem(2, "Button", "Cancel", "CancelButton"),
        };
        var (aids, closest) = Decide.RankNearMatches(items, "RunButton", null, "Button");
        Assert.Equal(new[] { 1, 0 }, aids);
        Assert.Empty(closest);
    }

    [Fact]
    public void RankNearMatchesFindsReorderedAndInflectedTokensInSameRole()
    {
        var items = new[]
        {
            new Decide.NearElem(0, "Text", "Group data importing and exporting", "lbl1"),
            new Decide.NearElem(1, "Group", "Group data importing and exporting", "grp1"),
            new Decide.NearElem(2, "Group", "Network adapter settings", "grp2"),
        };
        var (aids, closest) = Decide.RankNearMatches(items, "Import and export of group data", null, "Group");
        Assert.Empty(aids);
        Assert.Equal(new[] { 1 }, closest);
    }

    [Fact]
    public void RankNearMatchesHandlesSymbolPrefixAndExcludesAidMatchesFromClosest()
    {
        var items = new[]
        {
            new Decide.NearElem(0, "Button", "\u21ba  Rerun Checks", "Rerun"),
            new Decide.NearElem(1, "Button", "Rerun All Checks", "btnAll"),
        };
        var (aids, closest) = Decide.RankNearMatches(items, "Rerun", null, "Button");
        Assert.Equal(new[] { 0 }, aids);
        Assert.Equal(new[] { 1 }, closest);
    }

    [Fact]
    public void RankNearMatchesRejectsWeakOrShortStopwordOverlap()
    {
        var items = new[]
        {
            new Decide.NearElem(0, "Button", "Go to Help", "b1"),
            new Decide.NearElem(1, "Button", "Network Settings Advanced Options", "b2"),
        };
        var (_, c1) = Decide.RankNearMatches(items, "Save to Disk", null, "Button");
        Assert.Empty(c1);
        var (_, c2) = Decide.RankNearMatches(items, "Save Settings", null, "Button");
        Assert.Empty(c2);
    }

    [Fact]
    public void RankNearMatchesRespectsCapsAndHandlesEmptyQuery()
    {
        var items = new[]
        {
            new Decide.NearElem(0, "Button", "Save File", "s0"),
            new Decide.NearElem(1, "Button", "Save File As", "s1"),
            new Decide.NearElem(2, "Button", "Save File Copy", "s2"),
        };
        var (a0, c0) = Decide.RankNearMatches(items, "   ", null, "Button");
        Assert.Empty(a0);
        Assert.Empty(c0);

        var (_, c1) = Decide.RankNearMatches(items, null, "Save File", "Button", maxAid: 3, maxClosest: 2);
        Assert.Equal(2, c1.Count);
        Assert.Equal(0, c1[0]);
    }
}

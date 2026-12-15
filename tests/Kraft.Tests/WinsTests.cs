using Kraft;
using Xunit;

namespace Kraft.Tests;

public class WinsTests
{
    [Fact]
    public void UnopenableProcessIsForeign() =>
        Assert.Equal("other_account_or_higher_integrity", DecideWins.HiddenReason(false, -1, 12288));

    [Fact]
    public void HigherIntegrityIsForeignEqualIsNot()
    {
        Assert.Equal("other_account_or_higher_integrity", DecideWins.HiddenReason(true, 16384, 12288));
        Assert.Equal("not_in_allowlist", DecideWins.HiddenReason(true, 12288, 12288));
        Assert.Equal("not_in_allowlist", DecideWins.HiddenReason(true, -1, 12288));   // unknown level: no claim
    }

    [Fact]
    public void FallbackNameForGonePid()
    {
        Assert.Equal("?(exited)", DecideWins.FallbackName(null));
        Assert.Equal("setup.exe", DecideWins.FallbackName("setup.exe"));
    }

    [Fact]
    public void HiddenGroupedPerProcessWithoutTitles()
    {
        var g = DecideWins.GroupHidden(new[]
        {
            new DecideWins.HiddenWin("b.exe", true, 8192), new DecideWins.HiddenWin("A.exe", false, -1),
            new DecideWins.HiddenWin("a.exe", true, 8192), new DecideWins.HiddenWin("b.exe", true, 8192),
        }, 12288, 20);
        Assert.Equal(2, g.Count);
        Assert.Equal(("A.exe", 2, "other_account_or_higher_integrity"), (g[0].Proc, g[0].Windows, g[0].Reason));
        Assert.Equal(("b.exe", 2, "not_in_allowlist"), (g[1].Proc, g[1].Windows, g[1].Reason));
    }

    [Fact]
    public void HiddenListIsLimited() =>
        Assert.Equal(3, DecideWins.GroupHidden(Enumerable.Range(0, 10).Select(i => new DecideWins.HiddenWin("p" + i + ".exe", true, 0)), 0, 3).Count);

    [Theory]
    [InlineData(0, false)] [InlineData(4, true)] [InlineData(1, true)] [InlineData(-1, false)]
    public void StaleOnlyWhenSessionNotActive(int state, bool stale) => Assert.Equal(stale, DecideWins.ScreenMayBeStale(state));

    [Fact]
    public void StaleHintNamesState() => Assert.Contains("session Disconnected", DecideWins.StaleHint(4));

    [Fact]
    public void BildschirmVeraltetNachDwmZeit()
    {
        Assert.False(DecideWins.ComposeStale(1_000));
        Assert.False(DecideWins.ComposeStale(120_000));
        Assert.True(DecideWins.ComposeStale(22L * 3600 * 1000));
    }
}

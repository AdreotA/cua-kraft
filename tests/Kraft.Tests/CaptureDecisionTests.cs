using Xunit;

namespace Kraft.Tests;

public class CaptureDecisionTests
{
    [Theory]
    [InlineData("auto", 4, true)]
    [InlineData("auto", 0, false)]
    [InlineData("auto", -1, false)]
    [InlineData("screen", 4, false)]
    [InlineData("printwindow", 4, false)]
    public void OnlyAutomaticWindowCaptureSwitchesWhenDisconnected(string method, int state, bool expected) =>
        Assert.Equal(expected, Decide.PreferWindowCapture(method, state));

    [Fact]
    public void IgnorePaintedCaptionButKeepVisibleContent()
    {
        int Pixel(int x, int y) => y < 24 ? 0xffffff : unchecked((int)0xff000000);
        Assert.False(Decide.BlackClient(320, 224, Pixel));
        Assert.True(Decide.BlackClient(320, 200, (x, y) => Pixel(x, y + 24)));
        Assert.False(Decide.BlackClient(320, 200, (x, y) => x > 150 && y > 100 ? 1 : 0));
        Assert.False(Decide.BlackClient(0, 0, Pixel));
    }

    [Fact]
    public void OpenableHigherIntegrityWindowStillCountsAsForeign()
    {
        Assert.True(DecideWins.IsForeign(true, 16384, 12288));
        Assert.False(DecideWins.IsForeign(true, 12288, 12288));
    }
}

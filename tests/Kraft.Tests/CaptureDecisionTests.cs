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
    public void UniformClientDetectsWhiteAndSolidBlankCaptures()
    {
        int WhiteWithCaption(int x, int y) => y < 24 ? 0x202020 : 0xffffff;
        Assert.False(Decide.UniformClient(320, 224, WhiteWithCaption, out _));
        Assert.True(Decide.UniformClient(320, 200, (x, y) => WhiteWithCaption(x, y + 24), out int white));
        Assert.Equal(0xffffff, white);
        Assert.Contains("white", Decide.UniformClientCheck(white));

        Assert.True(Decide.UniformClient(320, 200, (x, y) => 0x000000, out int black));
        Assert.Equal(0, black);
        Assert.Contains("black", Decide.UniformClientCheck(black));

        Assert.True(Decide.UniformClient(320, 200, (x, y) => 0xf0f0f0, out int gray));
        Assert.Equal(0xf0f0f0, gray);
        Assert.Contains("#f0f0f0", Decide.UniformClientCheck(gray));

        Assert.False(Decide.UniformClient(320, 200, (x, y) => x > 150 && y > 100 ? 0x333333 : 0xffffff, out _));
        Assert.False(Decide.UniformClient(15, 15, (x, y) => 0xffffff, out _));
    }

    [Fact]
    public void OpenableHigherIntegrityWindowStillCountsAsForeign()
    {
        Assert.True(DecideWins.IsForeign(true, 16384, 12288));
        Assert.False(DecideWins.IsForeign(true, 12288, 12288));
    }
}

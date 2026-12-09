using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Regression tests for findings of 30.11. to 09.12.2026.
public class FindingTests
{
    // "copy password" button: nothing in the window changed, but the clipboard did
    [Fact]
    public void ClipboardChangeTurnsUnchangedIntoClipboardChanged() =>
        Assert.Equal("clipboard_changed", Decide.ClipboardEffect("unchanged", true));

    [Theory]
    [InlineData("unchanged", false, "unchanged")]
    [InlineData("window_opened", true, "window_opened")]
    [InlineData("changed", true, "changed")]
    public void ClipboardNeverHidesASeenEffect(string effect, bool clip, string want) =>
        Assert.Equal(want, Decide.ClipboardEffect(effect, clip));

    // switch in web content opened a confirmation dialog: "dialog_opened", not "unchanged"
    [Theory]
    [InlineData("unchanged", true, "dialog_opened")]
    [InlineData("changed", true, "dialog_opened")]
    [InlineData("unchanged", false, "unchanged")]
    [InlineData("window_opened", true, "window_opened")]
    [InlineData("window_closed", true, "window_closed")]
    public void WebDialog(string effect, bool dialog, string want) =>
        Assert.Equal(want, Decide.WebDialogEffect(effect, dialog));

    // rich edit returns line breaks as \r: the text set must count as set
    [Theory]
    [InlineData("a\rb\r", "a\r\nb", true)]
    [InlineData("a\r\nb", "a\nb", true)]
    [InlineData("a\rb", "a b", false)]
    [InlineData(null, "", false)]
    public void RichEditText(string have, string want, bool same) =>
        Assert.Equal(same, Decide.SameText(have, want));

    // briefly hung program: keep waiting within timeout_ms, stop before it
    [Theory]
    [InlineData(0, 10000, true)]
    [InlineData(9600, 10000, false)]
    [InlineData(500, 0, false)]
    public void HungWait(long waited, int timeout, bool keep) =>
        Assert.Equal(keep, Decide.KeepWaitingHung(waited, timeout));
}

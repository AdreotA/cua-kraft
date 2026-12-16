using Xunit;

namespace Kraft.Tests;

/// WinForms context menus are untitled top-level windows of a WinForms class, not #32768.
public class WinFormsMenuTests
{
    [Theory]
    [InlineData("WindowsForms10.Window.808.app.0.141b42a_r6_ad1", "", true)]
    [InlineData("WindowsForms10.Window.8.app.0.141b42a_r6_ad1", "Main form", false)]
    [InlineData("WindowsForms10.SysListView32.app.0.141b42a_r6_ad1", "", false)]
    [InlineData("#32768", "", false)]
    [InlineData(null, null, false)]
    public void Candidate(string cls, string title, bool want) => Assert.Equal(want, Decide.WinFormsMenuCandidate(cls, title));
}

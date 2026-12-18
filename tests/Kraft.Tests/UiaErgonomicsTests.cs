using Xunit;

namespace Kraft.Tests;

public class UiaErgonomicsTests
{
    [Theory]
    [InlineData("0", 0.0)]
    [InlineData("42", 42.0)]
    [InlineData("-12.5", -12.5)]
    [InlineData("  3.14  ", 3.14)]
    [InlineData("1e3", 1000.0)]
    public void RangeValueParsesInvariantNumbers(string text, double expected)
    {
        var got = Decide.RangeValue(text);
        Assert.NotNull(got);
        Assert.Equal(expected, got.Value, precision: 6);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("1,2")]
    [InlineData("1,000")]
    [InlineData("50%")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void RangeValueRejectsLocaleAndNonFiniteInputs(string text)
        => Assert.Null(Decide.RangeValue(text));

    [Theory]
    [InlineData(50.0, 50.0, true)]
    [InlineData(0.30000000000000004, 0.3, true)]
    [InlineData(1_000_000.5, 1_000_000.0, true)]
    [InlineData(50.0, 50.1, false)]
    [InlineData(double.NaN, 1.0, false)]
    [InlineData(double.PositiveInfinity, double.PositiveInfinity, false)]
    public void SameRangeValueUsesSmallTolerance(double current, double target, bool expected)
        => Assert.Equal(expected, Decide.SameRangeValue(current, target));

    [Theory]
    [InlineData("ambiguous_within", true)]
    [InlineData("bad_args", true)]
    [InlineData("not_allowed", true)]
    [InlineData("not_found", false)]
    [InlineData("stale_ref", false)]
    [InlineData("uia_timeout", false)]
    [InlineData("window_not_found", false)]
    [InlineData(null, false)]
    public void WaitFailFastOnlyMatchesPermanentSelectorErrors(string code, bool expected)
        => Assert.Equal(expected, Decide.WaitFailFast(code));

    [Fact]
    public void IsInteractiveChecksAnyActionablePattern()
    {
        Assert.False(Decide.IsInteractive(false, false, false, false, false, false));
        Assert.True(Decide.IsInteractive(true, false, false, false, false, false));
        Assert.True(Decide.IsInteractive(false, true, false, false, false, false));
        Assert.True(Decide.IsInteractive(false, false, true, false, false, false));
        Assert.True(Decide.IsInteractive(false, false, false, true, false, false));
        Assert.True(Decide.IsInteractive(false, false, false, false, true, false));
        Assert.True(Decide.IsInteractive(false, false, false, false, false, true));
    }

    [Theory]
    [InlineData("Button", true, false, false, false, true)]
    [InlineData("TabItem", false, false, false, true, true)]
    [InlineData("ListItem", false, false, false, true, true)]
    [InlineData("CheckBox", false, true, false, false, true)]
    [InlineData("TreeItem", false, false, true, false, true)]
    [InlineData("Button", false, false, false, false, false)]
    [InlineData("Pane", true, false, false, false, false)]
    [InlineData("Window", true, false, false, false, false)]
    [InlineData("Group", true, false, false, false, false)]
    [InlineData("Text", false, false, false, false, false)]
    public void IsInvokableAncestorRequiresNonContainerWithPattern(
        string role, bool inv, bool tog, bool exp, bool sel, bool expected)
        => Assert.Equal(expected, Decide.IsInvokableAncestor(role, inv, tog, exp, sel));

    [Theory]
    [InlineData("Window", true)]
    [InlineData("Document", true)]
    [InlineData("Menu", true)]
    [InlineData("List", true)]
    [InlineData("DataGrid", true)]
    [InlineData("Group", false)]
    [InlineData("Pane", false)]
    [InlineData("Custom", false)]
    [InlineData("Button", false)]
    public void StopsAncestorWalkAtRootAndCollectionBoundaries(string role, bool expected)
        => Assert.Equal(expected, Decide.StopsAncestorWalk(role));
}

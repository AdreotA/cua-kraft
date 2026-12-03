using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Regression tests for findings from real use (25.11.2026).
public class DecideTests
{
    // Finding "ListItem with within not found": the scope must be unique, never chosen silently.
    [Fact]
    public void ScopeWithTwoMatchesIsAmbiguousNotFirst()
    {
        var r = Decide.Scope(found: 2, index: -1, truncated: false, isRef: false);
        Assert.Equal("ambiguous_within", r.Error);
        Assert.Equal(-1, r.Pick);
    }

    [Fact]
    public void ScopeWithIndexPicksThatMatch()
    {
        Assert.Equal(1, Decide.Scope(2, 1, false, false).Pick);
        Assert.Equal("not_found", Decide.Scope(1, 1, false, false).Error);
    }

    // Review 26.11.2026: a single match from a truncated scope search must not be used (a second match may exist).
    [Fact]
    public void ScopeFromTruncatedSearchIsNotUsed()
    {
        var r = Decide.Scope(1, -1, truncated: true, isRef: false);
        Assert.Equal("unconfirmed", r.Error);
        Assert.Equal(-1, r.Pick);
        Assert.Null(Decide.Scope(1, -1, true, isRef: true).Error);
        Assert.Null(Decide.Scope(1, -1, false, false).Error);
        Assert.Equal("not_found", Decide.Scope(0, -1, false, false).Error);
    }

    // Measured: one select with within needed ~4.2 s, the attempt had 4 s and the scope used 2.2 s of it.
    [Fact]
    public void AttemptAfterTimeCutGetsAllRemainingTime()
    {
        Assert.Equal(4000, Decide.AttemptMs(false, 10000));
        Assert.Equal(9500, Decide.AttemptMs(true, 9500));
        Assert.Equal(500, Decide.AttemptMs(true, 100));
    }

    [Fact]
    public void ScopeLeavesTimeForTheTargetSearch()
    {
        Assert.Equal(2400, Decide.ScopeMs(4000));
        Assert.Equal(800, Decide.ScopeMs(500));
    }

    // Finding "set_value on a Win32 selection list": choose the exact entry, never a prefix.
    [Fact]
    public void ComboIndexIsExactNotPrefix()
    {
        var items = new[] { "1 Alle", "10 testint", "11 XBC_Test" };
        Assert.Equal(2, Decide.ComboIndex(items, "11 XBC_Test"));
        Assert.Equal(2, Decide.ComboIndex(items, " 11 xbc_test "));
        Assert.Equal(-1, Decide.ComboIndex(items, "1"));
        Assert.Equal(-1, Decide.ComboIndex(items, "11 XBC"));
    }

    [Theory]
    [InlineData("changed", true, true, false, "changed")]     // something outside the field reacted
    [InlineData("changed", false, true, false, "value_set")]  // Win32 field: value in place, window unchanged
    [InlineData("changed", false, true, true, "already")]     // same value as before
    [InlineData("changed", false, false, false, "changed")]   // web/UIA field: no reaction expected
    [InlineData("unchanged", false, true, false, "unchanged")]
    public void InputEffect(string effect, bool reacted, bool win32, bool same, string want)
    {
        Assert.Equal(want, Decide.InputEffect(effect, reacted, win32, same));
    }

    // 32-bit programs (MFC, WOW64): rows could not be read natively because only the 64-bit LVITEM layout existed.
    [Fact]
    public void LvItemLayoutFor32And64Bit()
    {
        Assert.Equal((20, 24), Decide.LvItemTextOffsets(true));
        Assert.Equal((24, 32), Decide.LvItemTextOffsets(false));
    }

    // Finding "field carries the name of a foreign caption": the label to the left wins over the help text to the right.
    [Fact]
    public void LabelIsTheTextLeftOfTheField()
    {
        var field = new double[] { 200, 100, 120, 20 };
        var texts = new (string, double[])[]
        {
            ("Suffix for name:", new double[] { 20, 102, 150, 16 }),
            ("The suffix is appended to the account name", new double[] { 330, 102, 250, 16 }),
            ("Account name:", new double[] { 20, 70, 150, 16 }),
        };
        Assert.Equal("Suffix for name", Decide.LabelFromLayout(field, texts));
        Assert.True(Decide.LabelDiffers("Suffix for name", "The suffix is appended to the account name"));
        Assert.False(Decide.LabelDiffers("Phone number", "Phone number:"));
    }

    [Fact]
    public void LabelFallsBackToTextAbove()
    {
        var field = new double[] { 20, 100, 200, 20 };
        var texts = new (string, double[])[] { ("Description", new double[] { 20, 80, 100, 16 }), ("far above", new double[] { 20, 10, 100, 16 }) };
        Assert.Equal("Description", Decide.LabelFromLayout(field, texts));
        Assert.Null(Decide.LabelFromLayout(field, new (string, double[])[] { ("right", new double[] { 300, 100, 50, 16 }) }));
    }

    [Fact]
    public void NormIgnoresAcceleratorsAndEllipsis()
    {
        Assert.Equal("trigger café alarm", Decide.Norm("&Trigger Café alarm...\tF5"));
    }
    // Live finding while fixing (25.11.2026): a fingerprint cut off by time ended at another element each time and
    // reported "reacted" for an unchanged window.
    [Fact]
    public void SignatureCutByTimeComparesOnlyTheCommonPart()
    {
        Assert.False(Decide.SignatureDiffers("T\nWindow|a\nList|b\nRow|1\n", "T\nWindow|a\nList|b\nRow|1\nRow|2\nRow|3\n"));
        Assert.True(Decide.SignatureDiffers("T\nWindow|a\nText|old\nRow|1\n", "T\nWindow|a\nText|new\nRow|1\n"));
        Assert.True(Decide.SignatureDiffers("C\nWindow|a\n", "C\nWindow|b\n"));
        Assert.False(Decide.SignatureDiffers("C\nWindow|a\n", "C\nWindow|a\n"));
        Assert.False(Decide.SignatureDiffers(null, "C\nWindow|a\n"));
    }

    [Fact]
    public void MenuTextWithoutAccelerator()
    {
        Assert.Equal("Trigger...", Decide.MenuText("&Trigger..."));
        Assert.Equal("Save & close", Decide.MenuText("Save && &close"));
    }
    // 0.6.1: CB_FINDSTRINGEXACT ignored case and took the first hit; exact text wins, case-only twins are ambiguous.
    [Fact]
    public void ComboIndexPrefersExactCaseAndRefusesTwins()
    {
        var items = new[] { "Test", "test", "Other" };
        Assert.Equal(1, Decide.ComboIndex(items, "test"));
        Assert.Equal(0, Decide.ComboIndex(items, "Test"));
        Assert.Equal(-2, Decide.ComboIndex(items, "TEST"));
        Assert.Equal(2, Decide.ComboIndex(items, "other"));
    }
    // 0.6.1: programs started by launch ran in System32; an old program then had no write access next to its EXE.
    [Fact]
    public void LaunchRunsInTheProgramFolderButNeverInKraft()
    {
        Assert.Equal(@"D:\app", Decide.LaunchDir(@"D:\app", true, @"C:\Tools\cua-kraft", @"C:\Windows\System32"));
        Assert.Equal(@"C:\Windows\System32", Decide.LaunchDir(@"C:\Tools\cua-kraft\bin", true, @"C:\Tools\cua-kraft", @"C:\Windows\System32"));
        Assert.Equal(@"C:\Windows\System32", Decide.LaunchDir(@"D:\gone", false, @"C:\Tools\cua-kraft", @"C:\Windows\System32"));
        Assert.Equal(@"C:\Windows\System32", Decide.LaunchDir(null, false, @"C:\Tools\cua-kraft", @"C:\Windows\System32"));
        Assert.Equal(@"C:\Tools\cua-kraft-2", Decide.LaunchDir(@"C:\Tools\cua-kraft-2", true, @"C:\Tools\cua-kraft", @"C:\Windows\System32"));
    }

    // 0.6.8: launch returned no window for programs that hand their window to another process (Notepad and Calculator
    // from the Store, Settings, File Explorer, a running Edge) and waited until its time limit (30 s by default).
    [Fact]
    public void LaunchPickPrefersTheStartedProcessAndTakesASingleHandOff()
    {
        Decide.LaunchCand C(int pid, bool owned = false, bool titled = true, bool allowed = true) => new(pid, owned, titled, allowed);
        // own titled window: at once, even next to another new window
        Assert.Equal(1, Decide.LaunchPick(new[] { C(50), C(10) }, 10, false, 100));
        // own window without a title yet: keep waiting
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(10, titled: false) }, 10, false, 5000));
        // another process: only after the started one exited or after the hand-off time
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(50) }, 10, false, 500));
        Assert.Equal(0, Decide.LaunchPick(new[] { C(50) }, 10, true, 300));
        Assert.Equal(0, Decide.LaunchPick(new[] { C(50) }, 10, false, 1200));
        // never popups, untitled windows or processes outside the allowlist
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(50, owned: true) }, 10, true, 5000));
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(50, titled: false) }, 10, true, 5000));
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(50, allowed: false) }, 10, true, 5000));
        Assert.Equal(1, Decide.LaunchPick(new[] { C(50, allowed: false), C(60) }, 10, true, 5000));
        // two candidates: do not guess
        Assert.Equal(-1, Decide.LaunchPick(new[] { C(50), C(60) }, 10, true, 5000));
    }

    // 0.6.2: date/time pickers could not be set at all (25 min lost in one test run).
    [Fact]
    public void DateTimeValueParsesDateTimeAndKeepsTheOtherPart()
    {
        var now = new DateTime(2026, 1, 15, 9, 30, 0);
        Assert.Equal(new DateTime(2026, 11, 30, 9, 30, 0), Decide.DateTimeValue("2026-11-30", now));
        Assert.Equal(new DateTime(2026, 11, 30, 9, 30, 0), Decide.DateTimeValue("30.11.2026", now));
        Assert.Equal(new DateTime(2026, 11, 30, 14, 5, 0), Decide.DateTimeValue("2026-11-30 14:05", now));
        Assert.Equal(new DateTime(2026, 11, 30, 14, 5, 7), Decide.DateTimeValue("2026-11-30T14:05:07", now));
        Assert.Equal(new DateTime(2026, 1, 15, 14, 5, 0), Decide.DateTimeValue("14:05", now));
        Assert.Null(Decide.DateTimeValue("30.13.2026", now));
        Assert.Null(Decide.DateTimeValue("tomorrow", now));
    }

    // 0.6.2: the first menu call after a dialog closed failed with a UIA error; Win32 menu bars open natively by mnemonic.
    [Fact]
    public void BarMenuByMnemonicOnlyWhenUnique()
    {
        Assert.Equal('a', Decide.Mnemonic("&Alarm"));
        Assert.Equal('e', Decide.Mnemonic("R&&D &Extras"));
        Assert.Equal('\0', Decide.Mnemonic("Extras"));
        var bar = new[] { "&File", "&Action", "&Edit", "&Settings", "E&xtras", "&?" };
        Assert.Equal(1, Decide.BarMenuByMnemonic(bar, "Action"));
        Assert.Equal(4, Decide.BarMenuByMnemonic(bar, "Extras"));
        Assert.Equal(5, Decide.BarMenuByMnemonic(bar, "?"));
        Assert.Equal(-1, Decide.BarMenuByMnemonic(bar, "View"));
        Assert.Equal(-1, Decide.BarMenuByMnemonic(new[] { "&Alarm", "&Archive" }, "Alarm"));   // same letter: UIA
        Assert.Equal(-1, Decide.BarMenuByMnemonic(new[] { "Alarm", "Archive" }, "Alarm"));     // no mnemonic
    }

    // Finding 30.11.2026 "black border in window screenshots": PrintWindow returns the DWM border of a classic window as
    // black lines (left/right 96 %, bottom 100 %; the title bar rows are painted). Values measured on a 966x754 MFC window.
    static Func<int, int, double> Lines(params double[][] perSide) => (side, i) => i < perSide[side].Length ? perSide[side][i] : 0.0;

    [Fact]
    public void EdgeTrimRemovesUnpaintedDwmBorder()
    {
        var dark = Lines(new[] { 0.959, 0.001 }, new[] { 0.0 }, new[] { 0.959, 0.001 }, new[] { 1.0, 0.002 });
        Assert.Equal(new[] { 1, 0, 1, 1 }, Decide.EdgeTrim(dark, 966, 754));
    }

    [Fact]
    public void EdgeTrimKeepsPaintedBorderAndDarkContent()
    {
        // Window that paints its own gray border (Chromium, screen copy): nothing black, nothing trimmed
        Assert.Equal(new[] { 0, 0, 0, 0 }, Decide.EdgeTrim(Lines(new[] { 0.0 }, new[] { 0.0 }, new[] { 0.0 }, new[] { 0.0 }), 1010, 713));
        // Black area that continues inwards (console, dark theme): content, stays
        var dark = Lines(new[] { 0.95, 0.95, 0.95, 0.95, 0.95 }, new[] { 0.0 }, new[] { 0.95, 0.9, 0.9, 0.9, 0.9 }, new[] { 1.0, 1.0, 1.0, 1.0, 1.0, 1.0 });
        Assert.Equal(new[] { 0, 0, 0, 0 }, Decide.EdgeTrim(dark, 800, 600));
        // Line inside only a little brighter (more than half as dark): no clear border, stays
        Assert.Equal(new[] { 0, 0, 0, 0 }, Decide.EdgeTrim(Lines(new[] { 0.95, 0.5 }, new[] { 0.0 }, new[] { 0.0 }, new[] { 0.0 }), 800, 600));
    }

    [Fact]
    public void EdgeTrimHandlesThickerBorderSmallDialogAndTinyImage()
    {
        // 2 lines at high DPI; small dialog whose title bar covers a third of the side lines
        var dark = Lines(new[] { 0.66, 0.65, 0.0 }, new[] { 0.0 }, new[] { 0.66, 0.1 }, new[] { 1.0, 0.3 });
        Assert.Equal(new[] { 2, 0, 1, 1 }, Decide.EdgeTrim(dark, 300, 150));
        // Never more than a quarter of the size
        Assert.Equal(new[] { 0, 0, 0, 0 }, Decide.EdgeTrim(Lines(new[] { 1.0, 1.0, 0.0 }, new[] { 1.0, 0.0 }, new[] { 1.0, 0.0 }, new[] { 1.0, 0.0 }), 3, 3));
    }

    [Fact]
    public void CommandButtonCoversWin32AndWinFormsPushButtons()
    {
        // Win32: push, default push, command link yes; check box (BS_AUTOCHECKBOX 3), radio (9), group box (7) no
        Assert.True(Decide.CommandButton("Button", 0x50010000, "Button"));
        Assert.True(Decide.CommandButton("Button", 0x50010001, null));
        Assert.True(Decide.CommandButton("Button", 0x5001000E, "Button"));
        Assert.False(Decide.CommandButton("Button", 0x50010003, "CheckBox"));
        Assert.False(Decide.CommandButton("Button", 0x50010009, null));
        Assert.False(Decide.CommandButton("Button", 0x50000007, null));
        // WinForms button as measured on a real WinForms tool (FlatStyle Standard = BS_OWNERDRAW): with UIA by role
        const string wf = "WindowsForms10.Button.app.0.2360855_r3_ad1";
        Assert.True(Decide.CommandButton(wf, 0x5601000B, "Button"));
        Assert.False(Decide.CommandButton(wf, 0x5601000B, "CheckBox"));
        Assert.False(Decide.CommandButton(wf, 0x5601000B, "RadioButton"));
        // without UIA: push and owner-drawn only
        Assert.True(Decide.CommandButton(wf, 0x5601000B, null));
        Assert.True(Decide.CommandButton(wf, 0x56010000, null));
        Assert.False(Decide.CommandButton(wf, 0x56010003, null));
        // other classes never
        Assert.False(Decide.CommandButton("Static", 0x50000000, null));
        Assert.False(Decide.CommandButton("WindowsForms10.Window.8.app.0.2360855_r3_ad1", 0, "Button"));
        Assert.False(Decide.CommandButton(null, 0, null));
    }

    [Fact]
    public void NativeButtonMatchByNameAidOrPart()
    {
        // MessageBox buttons read natively as "&Yes" / "&No", control IDs 6 / 7
        Assert.True(Decide.NativeButtonMatch("&Yes", 6, "Yes", null, null));
        Assert.True(Decide.NativeButtonMatch("&Yes", 6, "yes", null, null));
        Assert.True(Decide.NativeButtonMatch("&Yes", 6, null, null, "6"));
        Assert.True(Decide.NativeButtonMatch("&Yes", 6, "Yes", null, "6"));
        Assert.False(Decide.NativeButtonMatch("&Yes", 6, "Yes", null, "7"));
        Assert.False(Decide.NativeButtonMatch("&No", 7, "Yes", null, null));
        Assert.True(Decide.NativeButtonMatch("Start &Now", 1, null, "Start N", null));
        // nothing given: never a match (no blind click)
        Assert.False(Decide.NativeButtonMatch("&Yes", 6, null, null, null));
    }
}

using Kraft;
using Xunit;

namespace Kraft.Tests;

public class FastGuiTests
{
    [Theory]
    [InlineData(null, "full")]
    [InlineData("", "full")]
    [InlineData("full", "full")]
    [InlineData("FAST", "fast")]
    [InlineData("none", "none")]
    [InlineData("Events", "events")]
    [InlineData("bogus", null)]
    public void ParseVerifyMode_handles_valid_and_invalid(string input, string expected)
    {
        Assert.Equal(expected, Decide.ParseVerifyMode(input));
    }

    [Fact]
    public void Fast_mode_skips_close_grace_and_reaction_check()
    {
        Assert.Equal(0, Decide.CloseGraceMs("fast"));
        Assert.True(Decide.CloseGraceMs("full") > 0);
        Assert.False(Decide.CheckReaction("fast"));
        Assert.False(Decide.CheckReaction("none"));
        Assert.True(Decide.CheckReaction("full"));
    }

    [Fact]
    public void Adaptive_polling_starts_fast_and_backs_off()
    {
        Assert.True(Decide.EffectPollMs(0) < Decide.EffectPollMs(500));
        Assert.True(Decide.EffectPollMs(500) < Decide.EffectPollMs(1500));
        Assert.True(Decide.FastPollMs(0) < Decide.FastPollMs(300));
        Assert.True(Decide.SigIntervalMs(100, "fast") < Decide.SigIntervalMs(100, "full"));
        Assert.True(Decide.ReadyPollMs(0) < Decide.ReadyPollMs(1000));
        Assert.True(Decide.ReadyPollMs(1000) < Decide.ReadyPollMs(3000));
        Assert.True(Decide.WaitPollMs(0) < Decide.WaitPollMs(1500));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("auto", "auto")]
    [InlineData("DIFF", "diff")]
    [InlineData("tree", "tree")]
    [InlineData("compact", "compact")]
    [InlineData("weird", "invalid")]
    public void ParseAfterRead_handles_modes(string input, string expected)
    {
        Assert.Equal(expected, Decide.ParseAfterRead(input));
    }

    [Fact]
    public void AfterReadFullTree_switches_on_major_page_change()
    {
        Assert.True(Decide.AfterReadFullTree("tree", true, 20, 1, 0));
        Assert.True(Decide.AfterReadFullTree("compact", true, 20, 1, 0));
        Assert.False(Decide.AfterReadFullTree("diff", true, 20, 18, 0));
        Assert.True(Decide.AfterReadFullTree("auto", false, 20, 0, 0));
        Assert.False(Decide.AfterReadFullTree("auto", true, 20, 2, 1));   // 15% changed -> diff
        Assert.True(Decide.AfterReadFullTree("auto", true, 20, 10, 3));   // 65% changed -> full tree (wizard page turn)
    }

    [Fact]
    public void CompactKeep_filters_layout_wrappers_and_keeps_controls_and_text()
    {
        Assert.True(Decide.CompactKeep("Window", "Setup", isRoot: true, false, false));
        Assert.True(Decide.CompactKeep("Button", "Next >", false, true, false));
        Assert.True(Decide.CompactKeep("Edit", "Path", false, false, true));
        Assert.True(Decide.CompactKeep("Text", "Welcome to Setup", false, false, false));
        Assert.False(Decide.CompactKeep("Text", "   ", false, false, false));
        Assert.False(Decide.CompactKeep("Pane", "", false, false, false));
        Assert.False(Decide.CompactKeep("Group", "Options", false, false, false));
        Assert.False(Decide.CompactKeep("Image", "Banner", false, false, false));
        Assert.False(Decide.CompactKeep("TitleBar", "", false, false, false));
        Assert.True(Decide.CompactKeep("Custom", "Toggle", false, hasInteractivePattern: true, false));
    }

    [Fact]
    public void CompactDepths_flattens_omitted_containers()
    {
        // 0: Window (kept) -> 1: Pane (skip) -> 2: Group (skip) -> 3: Button (kept)
        //                                                       -> 4: List (kept) -> 5: ListItem (kept)
        var parents = new[] { -1, 0, 1, 2, 2, 4 };
        var kept = new[] { true, false, false, true, true, true };
        var depths = Decide.CompactDepths(parents, kept);
        Assert.Equal(new[] { 0, 1, 1, 1, 1, 2 }, depths);
    }

    [Fact]
    public void Batch_helpers_enforce_allowed_tools_fast_defaults_and_budget()
    {
        Assert.Contains("act", Decide.BatchAllowedTools);
        Assert.Contains("wait", Decide.BatchAllowedTools);
        Assert.Contains("verify", Decide.BatchAllowedTools);
        Assert.DoesNotContain("batch", Decide.BatchAllowedTools);
        Assert.DoesNotContain("screenshot", Decide.BatchAllowedTools);
        Assert.DoesNotContain("record", Decide.BatchAllowedTools);

        Assert.Equal("fast", Decide.BatchStepVerify("act", batchFast: true, stepIndex: 0, lastActIndex: 2, stepHasVerify: false));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: true, stepIndex: 1, lastActIndex: 2, stepHasVerify: false, nextUsesOpened: true));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: true, stepIndex: 2, lastActIndex: 2, stepHasVerify: false));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: true, stepIndex: 0, lastActIndex: 2, stepHasVerify: true));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: false, stepIndex: 0, lastActIndex: 2, stepHasVerify: false));
        Assert.Null(Decide.BatchStepVerify("read", batchFast: true, stepIndex: 0, lastActIndex: 2, stepHasVerify: false));

        Assert.Equal(10_000, Decide.BatchBudget(Array.Empty<int>()));
        Assert.Equal(35_000, Decide.BatchBudget(new[] { 10_000, 20_000 }));
        Assert.Equal(300_000, Decide.BatchBudget(new[] { 200_000, 200_000 }));
    }

    [Fact]
    public void WaitAnyKind_requires_exactly_one_condition()
    {
        Assert.Equal("element", Decide.WaitAnyKind(true, false, false, false));
        Assert.Equal("window_opened", Decide.WaitAnyKind(false, true, false, false));
        Assert.Equal("window_closed", Decide.WaitAnyKind(false, false, true, false));
        Assert.Equal("changed", Decide.WaitAnyKind(false, false, false, true));
        Assert.Null(Decide.WaitAnyKind(false, false, false, false));
        Assert.Null(Decide.WaitAnyKind(true, true, false, false));
    }

    [Fact]
    public void WinForms_control_classes_are_recognized_for_fast_native_paths()
    {
        Assert.True(Decide.IsEditClass("Edit"));
        Assert.True(Decide.IsEditClass("WindowsForms10.EDIT.app.0.141b42a_r6_ad1"));
        Assert.False(Decide.IsEditClass("Static"));
        Assert.True(Decide.IsButtonClass("Button"));
        Assert.True(Decide.IsButtonClass("WindowsForms10.BUTTON.app.0.141b42a_r6_ad1"));
        Assert.False(Decide.IsButtonClass("Edit"));
        Assert.True(Decide.IsComboBoxClass("ComboBox"));
        Assert.True(Decide.IsComboBoxClass("WindowsForms10.COMBOBOX.app.0.141b42a_r6_ad1"));
        Assert.True(Decide.IsReadOnlyEdit("Edit", 0x50010800));
        Assert.True(Decide.IsReadOnlyEdit("WindowsForms10.EDIT.app.0.141b42a_r6_ad1", 0x800));
        Assert.True(Decide.IsReadOnlyEdit("RICHEDIT50W", 0x804));
        Assert.False(Decide.IsReadOnlyEdit("Edit", 0x50010080));
        Assert.False(Decide.IsReadOnlyEdit("Static", 0x800));
    }

    [Fact]
    public void Hotpath_decisions_avoid_redundant_work()
    {
        // Only list-specific roles skip the list-skipping first search stage.
        Assert.True(Decide.DirectListSearchRole("ListItem"));
        Assert.True(Decide.DirectListSearchRole("DataItem"));
        Assert.True(Decide.DirectListSearchRole("HeaderItem"));
        Assert.False(Decide.DirectListSearchRole("Edit"));
        Assert.False(Decide.DirectListSearchRole("CheckBox"));
        Assert.False(Decide.DirectListSearchRole("Text"));
        Assert.False(Decide.DirectListSearchRole("Button"));
        Assert.False(Decide.DirectListSearchRole(null));

        // Child process snapshots are only needed for invoke/click/extensions when verification is enabled.
        Assert.True(Decide.NeedsChildProcessSnapshot("invoke", "full", false));
        Assert.True(Decide.NeedsChildProcessSnapshot("click", "fast", false));
        Assert.True(Decide.NeedsChildProcessSnapshot("custom_ext", "full", true));
        Assert.False(Decide.NeedsChildProcessSnapshot("set_value", "full", false));
        Assert.False(Decide.NeedsChildProcessSnapshot("type", "full", false));
        Assert.False(Decide.NeedsChildProcessSnapshot("toggle", "full", false));
        Assert.False(Decide.NeedsChildProcessSnapshot("select", "full", false));
        Assert.False(Decide.NeedsChildProcessSnapshot("invoke", "none", false));

        // Post-action target refresh is skipped for none, closed windows, and pending calls.
        Assert.True(Decide.SkipPostTargetRefresh("none", "sent", false));
        Assert.True(Decide.SkipPostTargetRefresh("full", "window_closed", false));
        Assert.True(Decide.SkipPostTargetRefresh("full", "window_opened", true));
        Assert.False(Decide.SkipPostTargetRefresh("full", "changed", false));
        Assert.False(Decide.SkipPostTargetRefresh("fast", "changed", false));

        // Trailing set_value/type in a fast batch uses fast verify; trailing invoke stays full.
        Assert.Equal("fast", Decide.BatchStepVerify("act", batchFast: true, stepIndex: 2, lastActIndex: 2, stepHasVerify: false, action: "set_value"));
        Assert.Equal("fast", Decide.BatchStepVerify("act", batchFast: true, stepIndex: 2, lastActIndex: 2, stepHasVerify: false, action: "type"));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: true, stepIndex: 2, lastActIndex: 2, stepHasVerify: false, action: "invoke"));
        Assert.Null(Decide.BatchStepVerify("act", batchFast: true, stepIndex: 2, lastActIndex: 2, stepHasVerify: false, nextUsesOpened: true, action: "set_value"));
    }

    [Fact]
    public void Walk_batching_leaf_skip_and_win32_aid_fastpath_rules_stay_safe()
    {
        // BatchChildrenRole: safe small containers only; never large/virtualized lists, grids, trees, documents or custom controls.
        Assert.True(Decide.BatchChildrenRole("Window"));
        Assert.True(Decide.BatchChildrenRole("Pane"));
        Assert.True(Decide.BatchChildrenRole("Tab"));
        Assert.True(Decide.BatchChildrenRole("ComboBox"));
        Assert.True(Decide.BatchChildrenRole("MenuBar"));
        Assert.False(Decide.BatchChildrenRole("List"));
        Assert.False(Decide.BatchChildrenRole("DataGrid"));
        Assert.False(Decide.BatchChildrenRole("Table"));
        Assert.False(Decide.BatchChildrenRole("Tree"));
        Assert.False(Decide.BatchChildrenRole("TreeItem"));
        Assert.False(Decide.BatchChildrenRole("Document"));
        Assert.False(Decide.BatchChildrenRole("Custom"));

        // IsLeafElement: universal leaves and Win32/WinForms leaf classes; never GroupBox (role Group, class Button) or WPF/Web Button (empty class).
        Assert.True(Decide.IsLeafElement("Text", ""));
        Assert.True(Decide.IsLeafElement("Image", ""));
        Assert.True(Decide.IsLeafElement("Thumb", ""));
        Assert.True(Decide.IsLeafElement("Button", "Button"));
        Assert.True(Decide.IsLeafElement("CheckBox", "WindowsForms10.BUTTON.app.0.141b42a_r6_ad1"));
        Assert.True(Decide.IsLeafElement("Edit", "Edit"));
        Assert.True(Decide.IsLeafElement("Document", "RICHEDIT50W"));
        Assert.False(Decide.IsLeafElement("Group", "Button"));
        Assert.False(Decide.IsLeafElement("Button", ""));
        Assert.False(Decide.IsLeafElement("TabItem", ""));
        Assert.False(Decide.IsLeafElement("Document", ""));
        Assert.False(Decide.IsLeafElement("ComboBox", "ComboBox"));

        // Win32 numeric aid fast-path excludes Chromium, WinForms, WPF and UWP frames.
        Assert.True(Decide.AllowsWin32AidFastPath("#32770"));
        Assert.True(Decide.AllowsWin32AidFastPath("MMCMainFrame"));
        Assert.False(Decide.AllowsWin32AidFastPath("Chrome_WidgetWin_1"));
        Assert.False(Decide.AllowsWin32AidFastPath("WindowsForms10.Window.8.app.0.141b42a_r6_ad1"));
        Assert.False(Decide.AllowsWin32AidFastPath("HwndWrapper[App;;1234]"));
        Assert.False(Decide.AllowsWin32AidFastPath("ApplicationFrameWindow"));
        Assert.False(Decide.AllowsWin32AidFastPath(""));

        Assert.True(Decide.TryParseWin32ControlId("1152", out int id1) && id1 == 1152);
        Assert.True(Decide.TryParseWin32ControlId("65535", out int id2) && id2 == 65535);
        Assert.False(Decide.TryParseWin32ControlId("0", out _));
        Assert.False(Decide.TryParseWin32ControlId("-1", out _));
        Assert.False(Decide.TryParseWin32ControlId("01152", out _));
        Assert.False(Decide.TryParseWin32ControlId("65536", out _));
        Assert.False(Decide.TryParseWin32ControlId("ListViewItem-0", out _));
        Assert.False(Decide.TryParseWin32ControlId(null, out _));
    }
}

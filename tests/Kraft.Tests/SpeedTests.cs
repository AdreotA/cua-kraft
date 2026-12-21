using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Event-driven verification, verify as boolean, batched web containers.
public class SpeedTests
{
    [Theory]
    [InlineData(null, true, "full")]
    [InlineData(null, false, "none")]
    [InlineData("fast", null, "fast")]
    [InlineData("events", null, "events")]
    [InlineData(null, null, "full")]
    [InlineData("bogus", null, null)]
    public void ParseVerifyArg_accepts_strings_and_booleans(string str, bool? flag, string expected)
    {
        Assert.Equal(expected, Decide.ParseVerifyArg(str, flag));
    }

    [Fact]
    public void Full_waits_four_times_longer_for_silence_than_fast()
    {
        Assert.Equal(250, Decide.QuietMs("fast", true, null));
        Assert.Equal(1000, Decide.QuietMs("full", false, null));
        Assert.Equal(1000, Decide.QuietMs("full", true, null));
        Assert.True(Decide.QuietMs("full", true, null) < 2500);
    }

    [Theory]
    [InlineData(149, 500, 500, false)]    // the silence must lie after the change, not before it
    [InlineData(150, 150, 150, true)]
    [InlineData(200, 149, 500, false)]    // the program is still raising events
    [InlineData(200, 500, 149, false)]    // a top-level window just moved
    public void Close_grace_ends_when_the_program_is_quiet(long graceMs, long sinceProcess, long sinceWindow, bool expected)
    {
        Assert.Equal(expected, Decide.GraceQuiet(graceMs, sinceProcess, sinceWindow));
    }

    [Theory]
    [InlineData(300, long.MaxValue, 300, 250, true)]    // nothing at all happened for longer than the quiet time
    [InlineData(100, long.MaxValue, 100, 250, false)]   // too soon after the action
    [InlineData(600, 100, 600, 250, false)]             // the program raised an event 100 ms ago
    [InlineData(600, 600, 50, 250, false)]              // a window appeared or was activated 50 ms ago
    [InlineData(900, 300, 300, 250, true)]              // a burst that settled 300 ms ago
    [InlineData(900, long.MaxValue, 900, 0, false)]     // quiet exit disabled
    public void QuietEnough_needs_silence_from_program_and_windows(long elapsed, long sinceProc, long sinceWin, int quiet, bool expected)
    {
        Assert.Equal(expected, Decide.QuietEnough(elapsed, sinceProc, sinceWin, quiet));
    }

    [Fact]
    public void Fast_mode_keeps_signature_walks_short()
    {
        Assert.True(Decide.SigBudgetMs("fast") < Decide.SigBudgetMs("full"));
        Assert.Equal(1200, Decide.SigBudgetMs("full"));
    }

    [Fact]
    public void Event_settle_is_short()
    {
        Assert.InRange(Decide.EventSettleMs, 10, 100);
    }

    [Theory]
    [InlineData(40, 40, false)]
    [InlineData(160, 40, false)]
    [InlineData(161, 40, true)]
    [InlineData(5000, 40, true)]
    [InlineData(500, 200, false)]
    [InlineData(801, 200, true)]
    public void Flat_web_container_detected(int children, int kidMax, bool expected)
    {
        Assert.Equal(expected, Decide.IsFlatBatch(children, kidMax));
    }

    [Theory]
    [InlineData("fast", true, null, 250)]
    [InlineData("fast", false, null, 1000)]   // implied by batch fast:true: as patient as full
    [InlineData("fast", true, "auto", 0)]     // second path would act twice on a late effect
    [InlineData("full", false, "auto", 0)]
    [InlineData("full", false, null, 1000)]
    [InlineData("events", true, null, 0)]     // has its own verdict
    [InlineData("none", true, null, 0)]
    public void Quiet_exit_by_mode(string mode, bool chosen, string fallback, int expected)
    {
        Assert.Equal(expected, Decide.QuietMs(mode, chosen, fallback));
    }

    [Theory]
    [InlineData("Group", true)]
    [InlineData("Pane", true)]
    [InlineData("Document", true)]    // flat pages are remembered after one batch (IsFlatBatch)
    [InlineData("Custom", true)]
    [InlineData("List", false)]
    [InlineData("Table", false)]
    [InlineData("DataGrid", false)]
    [InlineData("Tree", false)]
    [InlineData("TreeItem", false)]
    public void Web_container_batching_never_fetches_lists_whole(string role, bool expected)
    {
        Assert.Equal(expected, Decide.BatchDocChildrenRole(role));
    }

    [Theory]
    [InlineData("MenuItem", "MenuBar", false, 3, true)]      // no submenu
    [InlineData("MenuItem", "MenuBar", false, 0, false)]     // collapsed submenu: has children
    [InlineData("MenuItem", "MenuBar", false, -1, false)]    // state unknown (lean cache)
    [InlineData("Button", "TitleBar", false, -1, true)]
    [InlineData("Button", "ToolBar", false, -1, false)]
    [InlineData("CheckBox", "Group", true, -1, true)]
    [InlineData("RadioButton", "Group", true, -1, true)]
    [InlineData("CheckBox", "Pane", false, -1, false)]       // outside web content: WPF check boxes may hold content
    [InlineData("Button", "Group", true, -1, false)]         // web buttons can contain images/text
    [InlineData("Edit", "Group", true, -1, false)]
    public void Context_leaves_are_only_certain_ones(string role, string parent, bool inDoc, int expand, bool expected)
    {
        Assert.Equal(expected, Decide.IsLeafInContext(role, parent, inDoc, expand));
    }

    [Theory]
    [InlineData(3, 10, 60, 5000, false, null)]          // burst still running
    [InlineData(3, 40, 60, 5000, false, "reacted")]     // burst settled
    [InlineData(3, 5, 1000, 5000, true, "reacted")]     // never settles: budget decides
    [InlineData(0, long.MaxValue, 100, 5000, false, null)]
    [InlineData(0, long.MaxValue, 250, 5000, false, "silent")]
    [InlineData(0, long.MaxValue, 400, 100, false, null)]   // a top-level window just moved: wait for it
    [InlineData(0, long.MaxValue, 120, 50, true, "silent")]
    public void Events_verdict(long events, long sinceLast, long elapsed, long sinceWindow, bool over, string expected)
    {
        Assert.Equal(expected, Decide.EventsVerdict(events, sinceLast, elapsed, sinceWindow, over));
    }

    [Fact]
    public void Events_mode_reads_nothing_and_never_repeats_the_action()
    {
        Assert.True(Decide.UsesSignatures("full"));
        Assert.True(Decide.UsesSignatures("fast"));
        Assert.False(Decide.UsesSignatures("events"));
        Assert.False(Decide.UsesSignatures("none"));
        Assert.True(Decide.SkipPostTargetRefresh("events", "reacted", false));
        // a silent "copy" button still shows in the clipboard
        Assert.Equal("clipboard_changed", Decide.ClipboardEffect("silent", true));
        Assert.Equal("silent", Decide.ClipboardEffect("silent", false));
        Assert.Equal("reacted", Decide.ClipboardEffect("reacted", true));
    }

    [Theory]
    [InlineData("act", "unchanged", true)]
    [InlineData("act", "already", true)]
    [InlineData("act", "sent", false)]        // nobody looked: search again
    [InlineData("act", "silent", true)]
    [InlineData("act", "reacted", false)]
    [InlineData("act", "changed", false)]
    [InlineData("act", "window_opened", false)]
    [InlineData("act", "dialog_opened", false)]
    [InlineData("act", "value_set", false)]
    [InlineData("act", null, false)]
    [InlineData("read", null, true)]
    [InlineData("find", null, true)]
    [InlineData("verify", null, true)]
    [InlineData("windows", null, true)]
    [InlineData("menu", "unchanged", false)]
    [InlineData("wait", null, false)]
    [InlineData("close", "closed", false)]
    [InlineData("launch", null, false)]
    public void Batch_keeps_targets_only_while_nothing_changed(string tool, string effect, bool expected)
    {
        Assert.Equal(expected, Decide.BatchKeepsTargets(tool, effect));
    }

    [Fact]
    public void Batch_drops_targets_when_the_program_did_not_answer()
    {
        Assert.True(Decide.BatchKeepsTargets("act", "unchanged"));
        Assert.False(Decide.BatchKeepsTargets("act", "unchanged", busy: true));   // nobody could look
        Assert.True(Decide.BatchKeepsTargets("read", null, busy: true));
    }

    [Theory]
    [InlineData(true, "full", null, false, null, 1000)]
    [InlineData(true, "fast", null, true, null, 250)]
    [InlineData(true, "full", 400, false, null, 400)]
    [InlineData(true, "full", 0, false, null, 0)]         // wait the whole verify_ms
    [InlineData(true, "full", -5, false, null, 0)]
    [InlineData(true, "full", 1, false, null, 100)]       // a few milliseconds of silence say nothing
    [InlineData(true, "fast", 99999, true, null, 15000)]
    [InlineData(true, "full", 400, false, "auto", 0)]     // never before fallback auto, also when asked for
    [InlineData(false, "full", 400, false, null, 0)]      // no own event hook: silence is not known
    [InlineData(true, "events", 400, true, null, 0)]      // has its own verdict
    [InlineData(true, "none", 400, true, null, 0)]
    public void Silence_limit_of_a_call(bool ownEvents, string mode, int? requested, bool chosen, string fallback, int expected)
    {
        Assert.Equal(expected, Decide.EffectiveQuietMs(ownEvents, mode, requested, chosen, fallback));
    }
}

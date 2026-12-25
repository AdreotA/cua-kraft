using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Engine.Tests;

/// Findings of December 2026, reproduced on the fixture's classic Win32 window (mode=classic) and slow dialog (mode=slow).
[Collection("desktop")]
public class ClassicWindowTests
{
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);

    readonly EngineSession s;
    public ClassicWindowTests(EngineSession s) => this.s = s;

    static JsonObject Args(FixtureApp app, JsonObject o) { o["window"] = (long)app.Hwnd; return o; }
    static JsonObject TreeItem(string name) => new() { ["role"] = "TreeItem", ["name"] = name };

    /// The tree has no context menu of its own. After the posted right click it sends WM_CONTEXTMENU with the client point of
    /// the click as screen point: with the window in the top left corner that is the title bar, and the frame opens its
    /// system menu. That menu must not be taken for the context menu of the tree item.
    [Fact]
    public void SystemMenuIsNotTakenForAContextMenu()
    {
        using var app = FixtureApp.Start("Kraft Classic Menu", rows: 5, mode: "classic");
        SetWindowPos(app.Hwnd, 0, 0, 0, 0, 0, 0x1 | 0x4 | 0x10 /* NOSIZE | NOZORDER | NOACTIVATE */);
        var res = s.Call("menu", Args(app, new JsonObject { ["context"] = TreeItem("Root"), ["path"] = new JsonArray("Export...") }), out bool err);
        Assert.True(err);
        Assert.True((string)res["code"] == "menu_not_opened", res.ToJsonString());
        Assert.True((bool?)res["system_menu"] == true, res.ToJsonString());
        Assert.DoesNotContain(Wins.ForPid(app.Process.Id), w => w.IsMenu);
    }

    [Fact]
    public void ContextMenuOfATreeItemStillOpens()
    {
        using var app = FixtureApp.Start("Kraft Classic Menu 2", rows: 5, mode: "classic");
        s.Ok("menu", Args(app, new JsonObject { ["context"] = TreeItem("Menu root"), ["path"] = new JsonArray("Export...") }));
        app.WaitEvent("tree menu:2");
    }

    /// 700 rows with 7 columns and max_children above the number of rows: every cell must be there, whatever limit is given.
    [Fact]
    public void LargeMaxChildrenKeepsAllCells()
    {
        using var app = FixtureApp.Start("Kraft Classic List", rows: 700, mode: "classic");
        var res = s.Ok("read", Args(app, new JsonObject { ["within"] = new JsonObject { ["aid"] = "2100" }, ["max_children"] = 1000, ["max_elements"] = 10000 }));
        var tree = (string)res["tree"];
        var missing = Enumerable.Range(1, 700).Where(i => !tree.Contains("r" + i + "c7")).ToList();
        Assert.True(missing.Count == 0, missing.Count + " rows without their last cell; truncated " + res["truncated"] + ", " + res["ms"] + " ms");
        Assert.Null((string)res["truncated"]);
    }

    /// More rows than fit into the time, on a fast machine as well (at least 1 ms per cell): the read ends in time, says so and
    /// names the offset for the rest.
    [Fact]
    public void AVeryLargeListIsCutByTimeNotByTheServer()
    {
        using var app = FixtureApp.Start("Kraft Classic Huge", rows: 5000, mode: "slowrows");
        var res = s.Ok("read", Args(app, new JsonObject { ["within"] = new JsonObject { ["aid"] = "2100" }, ["max_children"] = 30000, ["max_elements"] = 50 }));
        Assert.True((int)res["ms"] < 6500 && res["truncated"] != null && (int)res["native_rows"] > 10, "truncated " + res["truncated"] + ", " + res["ms"] + " ms, native rows " + res["native_rows"]);
        Assert.Contains("more, offset]", (string)res["tree"]);
        Assert.Contains("r10c7", (string)res["tree"]);
    }

    /// One row alone takes longer (32 cells of 150 ms) than the call has left: the time limit counts within a row as well.
    [Theory]
    [InlineData(20, "r1c5")]                 // all rows fit into max_children: UI Automation has the cells sooner
    [InlineData(50, "[+50 more, offset]")]   // more rows: read natively, cut within the first row
    public void SlowCellsDoNotRunIntoTheLimitOfTheServer(int rows, string expected)
    {
        using var app = FixtureApp.Start("Kraft Classic Slow Cells", rows: rows, mode: "slowcells");
        var res = s.Call("read", Args(app, new JsonObject { ["within"] = new JsonObject { ["aid"] = "2100" } }), out bool err);
        Assert.False(err, res.ToJsonString());
        Assert.True((int)res["ms"] < 6500 && ((string)res["tree"]).Contains(expected), "truncated " + res["truncated"] + ", " + res["ms"] + " ms");
    }

    /// Every row is printed once, with all cells, the ID for act and its state, whatever the size of the list; with all rows
    /// there the read is not truncated.
    [Theory]
    [InlineData(5)]
    [InlineData(60)]
    public void AListRowIsPrintedOnceWithItsId(int rows)
    {
        using var app = FixtureApp.Start("Kraft Classic Short", rows: rows, mode: "classic");
        JsonObject list() => Args(app, new JsonObject { ["within"] = new JsonObject { ["aid"] = "2100" } });
        var tree = (string)s.Ok("read", list())["tree"];
        var id = System.Text.RegularExpressions.Regex.Match(tree, @"Row 2 (e\d+): Alarm 003 \| r3c2 ").Groups[1].Value;
        Assert.True(id != "" && tree.Split("Alarm 003").Length == 2 && tree.Contains("r" + rows + "c7"), tree);
        s.Ok("act", Args(app, new JsonObject { ["target"] = new JsonObject { ["id"] = id }, ["action"] = "select" }));
        var diff = (string)s.Ok("read", (JsonObject)With(list(), "since", "latest"))["diff"];
        Assert.True(diff.Split('\n', StringSplitOptions.RemoveEmptyEntries) is { Length: 1 } l && l[0].Contains("Row 2 " + id + " (selected)"), diff);
        var res = s.Ok("read", list());
        Assert.True(System.Text.RegularExpressions.Regex.IsMatch((string)res["tree"], @"Row 2 e\d+ \(selected\): Alarm 003 "), (string)res["tree"]);
        Assert.Null((string)res["truncated"]);
        Assert.Contains("\"r3c7\"", (string)s.Ok("read", (JsonObject)With(list(), "cells", true))["tree"]);
    }

    /// The window keeps the arrow keys for itself (WinForms does): the list never gets the posted key, and nothing was selected.
    [Theory]
    [InlineData("Alarm 003")]
    [InlineData("Alarm 001")]
    public void ARowIsSelectedAlthoughItsWindowKeepsTheArrowKeys(string row)
    {
        using var app = FixtureApp.Start("Kraft Classic Keys", rows: 5, mode: "classic");
        var res = s.Ok("act", Args(app, new JsonObject { ["target"] = new JsonObject { ["role"] = "ListItem", ["name"] = row }, ["action"] = "select" }));
        Assert.True((string)res["effect"] == "changed" && ((JsonArray)res["list"]["selected"]).Count == 1 && (int)res["ms"] < 3000, res.ToJsonString());
    }

    /// A field kraft does not know is not dropped: the click would go to whatever matches the rest.
    [Theory]
    [InlineData("act", "{\"target\":{\"aid\":\"install\",\"text\":\"Cancel\"},\"action\":\"invoke\"}", "text")]
    [InlineData("act", "{\"target\":{\"role\":\"Button\",\"within\":{\"title\":\"Kraft\"}},\"action\":\"invoke\"}", "title")]
    [InlineData("find", "{\"target\":{\"automation_id\":\"install\"}}", "automation_id")]
    [InlineData("find", "{\"window\":{\"name\":\"Kraft Classic Field\"},\"target\":{\"aid\":\"install\"}}", "name")]
    public void AnUnknownSelectorFieldIsNamed(string tool, string json, string field)
    {
        using var app = FixtureApp.Start("Kraft Classic Field", rows: 5, mode: "classic");
        var args = JsonNode.Parse(json).AsObject();
        var res = s.Call(tool, args["window"] == null ? Args(app, args) : args, out bool err);
        Assert.True(err && (string)res["code"] == "bad_args" && ((string)res["error"]).Contains("\"" + field + "\""), res.ToJsonString());
        Assert.Equal(new[] { "shown" }, app.Events());
    }

    static JsonObject With(JsonObject o, string key, JsonNode value) { o[key] = value; return o; }

    /// An installer keeps its window and only changes the title: window_opened with a title filter means "a window with
    /// this title is there now".
    [Fact]
    public void WaitWindowOpenedSeesATitleChange()
    {
        using var app = FixtureApp.Start("Kraft Classic Setup", rows: 5, mode: "classic");
        s.Ok("act", Args(app, new JsonObject { ["target"] = new JsonObject { ["name"] = "Install", ["role"] = "Button" }, ["action"] = "invoke", ["verify"] = "none" }));
        var res = s.Call("wait", new JsonObject
        {
            ["any"] = new JsonArray(new JsonObject { ["window_opened"] = new JsonObject { ["title_contains"] = "Setup: Completed" } }), ["timeout_ms"] = 6000,
        }, out bool err);
        Assert.False(err, res.ToJsonString());
        Assert.True((bool)res["title_changed"]);
        Assert.Equal((long)app.Hwnd, (long)res["opened"][0]["hwnd"]);
    }

    /// A window that matched before the wait started is not reported as opened, but the timeout names it.
    [Fact]
    public void WaitWindowOpenedNamesAWindowThatWasAlreadyOpen()
    {
        using var app = FixtureApp.Start("Kraft Classic Already", rows: 5, mode: "classic");
        var res = s.Call("wait", new JsonObject
        {
            ["any"] = new JsonArray(new JsonObject { ["window_opened"] = new JsonObject { ["title_contains"] = "Classic Already" } }), ["timeout_ms"] = 700,
        }, out bool err);
        Assert.True(err);
        Assert.Equal("wait_timeout", (string)res["code"]);
        Assert.Equal((long)app.Hwnd, (long)res["already_open"][0]["hwnd"]);
    }

    /// UI Automation answers too late: the dialog's buttons come from the Win32 view instead of an almost empty tree.
    [Theory]
    [InlineData("slow")]           // the window itself is late: uia_timeout before
    [InlineData("slowbuttons")]    // only the buttons are late: the window without its buttons before
    public void SlowDialogIsReadNatively(string mode)
    {
        using var app = FixtureApp.Start("Kraft Slow", mode: mode);
        var res = s.Call("read", Args(app, new JsonObject()), out bool err);
        Assert.False(err, res.ToJsonString());
        Assert.True((bool?)res["uia_incomplete"] == true, res.ToJsonString());
        Assert.Contains("Yes", (string)res["tree"]);
        Assert.Contains("No", (string)res["tree"]);
        s.Ok("act", Args(app, new JsonObject { ["target"] = new JsonObject { ["name"] = "Yes", ["role"] = "Button" }, ["action"] = "invoke" }));
        app.WaitEvent("yes");
    }

    /// Windows counts the program as hung: messages fail at once, the captions still come. A wrong selector is named
    /// without waiting for the program.
    [Fact]
    public void HungProgramKeepsItsCaptions()
    {
        using var app = FixtureApp.Start("Kraft Hung", mode: "hung");
        for (var sw = System.Diagnostics.Stopwatch.StartNew(); !Native.IsHungAppWindow(app.Hwnd) && sw.ElapsedMilliseconds < 15_000; Thread.Sleep(100)) { }
        var res = s.Ok("read", Args(app, new JsonObject { ["native"] = true }));
        Assert.True((bool?)res["busy"] == true && ((string)res["tree"]).Contains("Yes"), res.ToJsonString());
        res = s.Call("act", Args(app, new JsonObject { ["action"] = "invoke", ["target"] = new JsonObject { ["name"] = true }, ["timeout_ms"] = 1500 }), out _);
        Assert.True((string)res["code"] == "bad_args", res.ToJsonString());
    }

    /// closest_windows, already_open and title changes must not tell titles of programs outside the allowlist.
    [Fact]
    public void WindowsOfOtherProgramsAreNotNamed()
    {
        var other = Path.Combine(Path.GetDirectoryName(Paths.Fixture), "other-program.exe");
        File.Copy(Paths.Fixture, other, true);   // the starter finds the program next to it: same window, not an allowed name
        try
        {
            using var app = FixtureApp.Start("Kraft Secret Report 4711", rows: 5, mode: "classic", exe: other);
            foreach (var (tool, args) in new[]
            {
                ("read", """{"window":{"title":"Kraft Secret Report"}}"""),
                ("read", """{"window":{"title_contains":"Secret Report 471"}}"""),
                ("wait", """{"any":[{"window_opened":{"title_contains":"Secret Report"}}],"timeout_ms":400}"""),
            })
            {
                var res = s.Call(tool, JsonNode.Parse(args).AsObject(), out bool err);
                Assert.True(err);
                Assert.DoesNotContain("4711", res.ToJsonString());
            }
        }
        finally { File.Delete(other); }
    }

    /// pid belongs to the window selector everywhere, so it counts in the window_opened filter as well.
    [Fact]
    public void WindowOpenedFilterTakesThePid()
    {
        using var app = FixtureApp.Start("Kraft Classic Pid", rows: 5, mode: "classic");
        JsonObject Wait(int pid) => s.Call("wait", new JsonObject
        {
            ["any"] = new JsonArray(new JsonObject { ["window_opened"] = new JsonObject { ["title_contains"] = "Classic Pid", ["pid"] = pid } }), ["timeout_ms"] = 400,
        }, out _);
        Assert.NotNull(Wait(app.Process.Id)["already_open"]);
        Assert.Null(Wait(app.Process.Id + 1)["already_open"]);
    }

    /// The title changed since the caller last saw the window: the error names the window that is probably meant.
    [Fact]
    public void WindowNotFoundNamesTheClosestTitle()
    {
        using var app = FixtureApp.Start("Kraft Classic Console - [Root\\Personal]", rows: 5, mode: "classic");
        var res = s.Call("read", new JsonObject { ["window"] = new JsonObject { ["title"] = "Kraft Classic Console - [Root]" } }, out bool err);
        Assert.True(err);
        Assert.Equal("window_not_found", (string)res["code"]);
        Assert.Equal((long)app.Hwnd, (long)res["closest_windows"][0]["hwnd"]);
    }

    /// Control IDs are numbers, so callers write them as numbers: the criterion must count, not be dropped without a word.
    [Fact]
    public void NumericAutomationIdSelectsTheControl()
    {
        using var app = FixtureApp.Start("Kraft Classic Number", rows: 5, mode: "classic");
        var res = s.Ok("find", Args(app, new JsonObject { ["target"] = new JsonObject { ["aid"] = 2100 } }));
        Assert.True((int)res["count"] == 1 && (string)res["matches"][0]["aid"] == "2100", res.ToJsonString());
    }

    static JsonObject Edit(string name, string text) => new() { ["target"] = new JsonObject { ["role"] = "Edit", ["name"] = name }, ["action"] = "set_value", ["text"] = text };

    /// The wait for a reaction to a text ends with the silence of the program, but not before a delayed filter has run.
    [Theory]
    [InlineData("Filter", true, 800)]
    [InlineData("First", false, 750)]
    public void AReactionToATextIsWaitedForAsLongAsNeeded(string field, bool reacts, int maxMs)
    {
        using var app = FixtureApp.Start("Kraft Classic Text", rows: 5, mode: "classic");
        var res = s.Ok("act", Args(app, Edit(field, "abc")));
        Assert.True((bool)res["reacted"] == reacts && (int)res["ms"] < maxMs && (string)res["target"]["value"] == "abc", res.ToJsonString());
    }

    /// A menu command that changes the window is done at once and says so; one that shows nothing yet is waited for: its
    /// dialog comes a second later.
    [Theory]
    [InlineData("classic", "{\"context\":{\"role\":\"TreeItem\",\"name\":\"Menu root\"},\"path\":[\"Export...\"]}", "changed", null)]
    [InlineData("classic", "{\"context\":{\"role\":\"TreeItem\",\"name\":\"Menu root\"},\"path\":[\"Properties...\"]}", "window_opened", "Properties")]
    [InlineData(null, "{\"context\":{\"role\":\"ListItem\",\"name\":\"Item 0002\"},\"path\":[\"Delete\"]}", "changed", null)]
    [InlineData(null, "{\"path\":[\"File\",\"Reset\"]}", "changed", null)]
    [InlineData(null, "{\"path\":[\"File\",\"Print...\"]}", "window_opened", "Print")]
    // a list cut off at another row each time is not a change
    [InlineData("slowrows", "{\"context\":{\"role\":\"TreeItem\",\"name\":\"Menu root\"},\"path\":[\"Properties...\"]}", "window_opened", "Properties")]
    // WPF: the popup of the open menu lies below the window, without a menu role; that it closes is not a change
    [InlineData("wpf", "{\"path\":[\"File\",\"Print...\"]}", "window_opened", "Print")]
    [InlineData("wpf", "{\"path\":[\"File\",\"Reset\"]}", "changed", null)]
    // an explicit verify_ms waits for the window behind the first change, and still reports the change if none comes
    [InlineData(null, "{\"path\":[\"File\",\"Publish...\"],\"verify_ms\":3000}", "window_opened", "Publish")]
    [InlineData(null, "{\"path\":[\"File\",\"Reset\"],\"verify_ms\":1100}", "changed", null)]
    public void AMenuCommandIsWaitedForUntilItsEffectIsKnown(string mode, string json, string effect, string opened)
    {
        using var app = FixtureApp.Start("Kraft Menu Effect", rows: 5, mode: mode);
        var res = s.Ok("menu", Args(app, JsonNode.Parse(json).AsObject()));
        Assert.True((string)res["effect"] == effect && (opened == null ? (int)res["ms"] < 1300 : (string)res["opened"]?[0]?["title"] == opened), res.ToJsonString());
    }

    /// A command without any effect: the menu that closes is not one.
    [Theory]
    [InlineData("wpf", "{\"path\":[\"File\",\"Quiet\"]}")]
    [InlineData("wpf", "{\"path\":[\"File\",\"Quiet\"],\"verify_ms\":1500}")]
    public void AMenuCommandWithoutEffectIsNotAChange(string mode, string json)
    {
        using var app = FixtureApp.Start("Kraft Menu Quiet", rows: 5, mode: mode);
        var res = s.Ok("menu", Args(app, JsonNode.Parse(json).AsObject()));
        Assert.True((string)res["effect"] == "unchanged" && res["hint"] == null, res.ToJsonString());
    }

    /// A window object copied from a result means that window, not every window with its title.
    [Fact]
    public void ACopiedWindowIsCheckedByItsHandle()
    {
        using var other = FixtureApp.Start("Kraft Twin", rows: 5, mode: "classic");
        JsonNode copy;
        using (var app = FixtureApp.Start("Kraft Twin", rows: 5, mode: "classic"))
        {
            copy = ((JsonArray)s.Ok("windows", new JsonObject { ["process"] = "kraft-fixture.exe" })["windows"]).First(x => (long)x["hwnd"] == (long)app.Hwnd).DeepClone();
            Assert.True((bool)s.Ok("verify", new JsonObject { ["checks"] = new JsonArray(new JsonObject { ["window_open"] = copy.DeepClone() }) })["ok"]);
        }
        var res = s.Ok("verify", new JsonObject { ["checks"] = new JsonArray(new JsonObject { ["window_closed"] = copy }) });
        Assert.True((bool)res["ok"], res.ToJsonString());
    }

    /// The program works for 3.5 s and shows the result only then.
    [Fact]
    public void AChangeAfterALongCommandIsSeen()
    {
        using var app = FixtureApp.Start("Kraft Menu Busy", rows: 5);
        var res = s.Ok("menu", Args(app, new JsonObject { ["path"] = new JsonArray("File", "Rebuild") }));
        Assert.True((string)res["effect"] == "changed" && res["hint"] == null, res.ToJsonString());
        app.WaitEvent("rebuilt");
    }

    /// Tools with conditions: a criterion of the wrong type is an error at once, neither dropped nor waited for.
    [Theory]
    [InlineData("wait", "{\"window\":\"Kraft Title\",\"timeout_ms\":3000}", "window")]
    [InlineData("wait", "{\"window\":{\"title\":true},\"timeout_ms\":3000}", "title")]
    [InlineData("wait", "{\"any\":[{\"window_closed\":true,\"window\":{\"pid\":\"abc\"}}],\"timeout_ms\":3000}", "pid")]
    [InlineData("verify", "{\"checks\":[{\"window_open\":{\"process\":\"kraft-fixture.exe\",\"title\":true}}]}", "title")]
    [InlineData("verify", "{\"checks\":[{\"window_closed\":{\"process\":\"not-running.exe\",\"pid\":\"abc\"}}]}", "pid")]
    // "gone" and "exists: false" held at once for a window that is not there, whatever the selector said
    [InlineData("wait", "{\"window\":{\"title\":\"Not There\"},\"element\":{\"name\":true},\"gone\":true,\"timeout_ms\":3000}", "name")]
    [InlineData("wait", "{\"any\":[{\"element\":{\"aid\":true},\"gone\":true,\"window\":{\"title\":\"Not There\"}}],\"timeout_ms\":3000}", "aid")]
    [InlineData("verify", "{\"window\":{\"title\":\"Not There\"},\"checks\":[{\"element\":{\"name\":true},\"exists\":false}]}", "name")]
    [InlineData("windows", "{\"process\":true}", "process")]
    public void AWrongCriterionFailsAtOnce(string tool, string json, string badKey)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var res = s.Call(tool, JsonNode.Parse(json).AsObject(), out bool err);
        Assert.True(err && (string)res["code"] == "bad_args" && ((string)res["error"]).Contains(badKey) && sw.ElapsedMilliseconds < 2000, sw.ElapsedMilliseconds + " ms " + res.ToJsonString());
    }

    [Fact]
    public void VerifyTakesTruthValuesAsText()
    {
        using var app = FixtureApp.Start("Kraft Classic Verify", rows: 5, mode: "classic");
        var res = s.Ok("verify", Args(app, new JsonObject { ["checks"] = new JsonArray(new JsonObject { ["element"] = new JsonObject { ["name"] = "Install", ["role"] = "Button" }, ["enabled"] = "true" }) }));
        Assert.True((bool)res["ok"], res.ToJsonString());
    }

    [Theory]
    [InlineData("{\"window\":\"HWND\"}", null)]
    [InlineData("{\"window\":HWND,\"timeout_ms\":\"3000\"}", null)]
    [InlineData("{\"window\":HWND,\"timeout_ms\":\"soon\"}", "timeout_ms")]
    [InlineData("{\"window\":{\"hwnd\":\"HWND\"},\"max_children\":\"50\",\"compact\":\"true\"}", null)]
    [InlineData("{\"window\":\"Kraft Classic Args\"}", "window")]
    [InlineData("{\"window\":HWND,\"max_children\":\"many\"}", "max_children")]
    [InlineData("{\"window\":HWND,\"compact\":\"maybe\"}", "compact")]
    public void ArgumentsOfTheWrongTypeAreConvertedOrNamed(string json, string badKey)
    {
        using var app = FixtureApp.Start("Kraft Classic Args", rows: 5, mode: "classic");
        var res = s.Call("read", JsonNode.Parse(json.Replace("HWND", ((long)app.Hwnd).ToString())).AsObject(), out bool err);
        if (badKey == null) { Assert.False(err, res.ToJsonString()); return; }
        Assert.True(err);
        Assert.True((string)res["code"] == "bad_args" && ((string)res["error"]).Contains(badKey), res.ToJsonString());
    }
}

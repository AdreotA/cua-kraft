using System.Diagnostics;
using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Engine.Tests;

/// The tools end to end through Server.Handle against the fixture window. Every effect is checked in the fixture's
/// own event log, not only in what the tool reports.
[Collection("desktop")]
public class EngineTests
{
    readonly EngineSession s;
    readonly FixtureApp app;

    public EngineTests(EngineSession s)
    {
        this.s = s; app = s.App;
        CloseSettingsDialog();
        app.Mark();
    }

    JsonObject W(JsonObject o) { o["window"] = s.Window; return o; }

    void CloseSettingsDialog()
    {
        var h = FixtureApp.TopLevel(app.Process.Id, "Settings");
        if (h != IntPtr.Zero) s.Call("close", new JsonObject { ["window"] = (long)h }, out _);
    }

    [Fact]
    public void InitializeAndToolsListDescribeTheCoreTools()
    {
        var init = s.Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" })["result"];
        Assert.Equal("cua-kraft", (string)init["serverInfo"]["name"]);
        var tools = s.Rpc("tools/list")["result"]["tools"].AsArray().Select(t => (string)t["name"]).ToHashSet();
        Assert.Equal(Tools.CoreNames.OrderBy(x => x), tools.OrderBy(x => x));
        Assert.DoesNotContain("probe", tools);
        var unknown = s.Call("probe", new JsonObject(), out bool err);
        Assert.True(err);
        Assert.Equal("not_allowed", (string)unknown["code"]);
    }

    [Fact]
    public void WindowsListsTheFixtureAndReadShowsItsControls()
    {
        var wins = s.Ok("windows", new JsonObject { ["process"] = "kraft-fixture.exe" });
        Assert.Contains("Kraft Fixture Engine", wins.ToJsonString());
        var text = (string)s.Ok("read", W(new JsonObject { ["max_elements"] = 200 }))["tree"];
        foreach (var expected in new[] { "Apply", "Notes", "Settings...", "Enabled", "Items" })
            Assert.Contains(expected, text);
    }

    [Fact]
    public void DuplicateNamesAreRefusedUntilScopedWithWithin()
    {
        var r = s.Call("act", W(new JsonObject { ["target"] = new JsonObject { ["name"] = "Apply" }, ["action"] = "invoke" }), out bool err);
        Assert.True(err);
        Assert.Equal("ambiguous_target", (string)r["code"]);
        s.Ok("act", W(new JsonObject
        {
            ["target"] = new JsonObject { ["name"] = "Apply", ["within"] = new JsonObject { ["name"] = "Target", ["role"] = "Group" } },
            ["action"] = "invoke",
        }));
        app.WaitEvent("apply:target");
        Assert.DoesNotContain("apply:source", app.Events());
    }

    [Fact]
    public void UnnamedComboBoxIsChosenLikeAUserSelection()
    {
        var r = s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["role"] = "ComboBox" }, ["action"] = "set_value", ["text"] = "Blue" }));
        app.WaitEvent("combo:Blue");
        Assert.NotEqual("unchanged", (string)r["effect"]);
    }

    [Fact]
    public void SetValueThenInvokeSaves()
    {
        s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["aid"] = "notes" }, ["action"] = "set_value", ["text"] = "hello world" }));
        s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["name"] = "Save", ["role"] = "Button" }, ["action"] = "invoke" }));
        app.WaitEvent("save:hello world");
    }

    [Fact]
    public void CheckBoxSetToggleIsIdempotent()
    {
        var t = new JsonObject { ["name"] = "Enabled", ["role"] = "CheckBox" };
        s.Ok("act", W(new JsonObject { ["target"] = t.DeepClone(), ["action"] = "set_toggle", ["state"] = "on" }));
        var again = s.Ok("act", W(new JsonObject { ["target"] = t.DeepClone(), ["action"] = "set_toggle", ["state"] = "on" }));
        Assert.Equal("already", (string)again["effect"]);
        s.Ok("act", W(new JsonObject { ["target"] = t.DeepClone(), ["action"] = "set_toggle", ["state"] = "off" }));
        Assert.Contains("check:off", app.WaitEvent("check:off"));
    }

    [Fact]
    public void RowOfALargeListIsSelectedQuickly()
    {
        var sw = Stopwatch.StartNew();
        var r = s.Ok("act", W(new JsonObject
        {
            ["target"] = new JsonObject { ["name"] = "Item 1500", ["role"] = "ListItem", ["within"] = new JsonObject { ["aid"] = "items" } },
            ["action"] = "select",
        }));
        app.WaitEvent("select:Item 1500", context: r.ToJsonString());
        Assert.True(sw.ElapsedMilliseconds < 10_000, "select took " + sw.ElapsedMilliseconds + " ms");
    }

    [Fact]
    public void ContextMenuCommandRunsOnTheSelectedRow()
    {
        // the row and its first cell carry the same name: the role picks the row
        var row = new JsonObject { ["name"] = "Item 0042", ["role"] = "ListItem", ["within"] = new JsonObject { ["aid"] = "items" } };
        s.Ok("act", W(new JsonObject { ["target"] = row.DeepClone(), ["action"] = "select" }));
        app.WaitEvent("select:Item 0042");
        s.Ok("menu", W(new JsonObject { ["context"] = row.DeepClone(), ["path"] = new JsonArray("Delete") }));
        app.WaitEvent("context:delete:Item 0042");
    }

    [Fact]
    public void MenuBarPathIntoASubmenu()
    {
        s.Ok("menu", W(new JsonObject { ["path"] = new JsonArray("View", "Sort", "By size") }));
        app.WaitEvent("menu:sort:size");
    }

    [Fact]
    public void ModalDialogOpensIsFilledAndCloses()
    {
        var open = s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["name"] = "Settings...", ["role"] = "Button" }, ["action"] = "invoke" }));
        app.WaitEvent("dialog:open");
        Assert.Equal("window_opened", (string)open["effect"]);
        IntPtr dlg = IntPtr.Zero;
        for (var sw = Stopwatch.StartNew(); dlg == IntPtr.Zero && sw.ElapsedMilliseconds < 5000; Thread.Sleep(50))
            dlg = FixtureApp.TopLevel(app.Process.Id, "Settings");
        Assert.NotEqual(IntPtr.Zero, dlg);
        // the main window is disabled by the modal dialog: acting on it reports the blocking dialog
        var blocked = s.Call("act", W(new JsonObject { ["target"] = new JsonObject { ["name"] = "Save", ["role"] = "Button" }, ["action"] = "invoke", ["timeout_ms"] = 500 }), out bool err);
        Assert.True(err);
        Assert.Equal("blocked", (string)blocked["code"]);
        s.Ok("act", new JsonObject { ["window"] = (long)dlg, ["target"] = new JsonObject { ["aid"] = "displayName" }, ["action"] = "set_value", ["text"] = "Alpha" });
        var ok = s.Ok("act", new JsonObject { ["window"] = (long)dlg, ["target"] = new JsonObject { ["name"] = "OK", ["role"] = "Button" }, ["action"] = "invoke" });
        app.WaitEvent("dialog:ok:Alpha");
        Assert.Equal("window_closed", (string)ok["effect"]);
    }

    [Fact]
    public void BatchRunsStepsAndVerifyReadsTheResult()
    {
        var r = s.Ok("batch", new JsonObject
        {
            ["window"] = s.Window,
            ["steps"] = new JsonArray(
                new JsonObject { ["tool"] = "act", ["args"] = new JsonObject { ["target"] = new JsonObject { ["aid"] = "notes" }, ["action"] = "set_value", ["text"] = "batch run" } },
                new JsonObject { ["tool"] = "act", ["args"] = new JsonObject { ["target"] = new JsonObject { ["name"] = "Save", ["role"] = "Button" }, ["action"] = "invoke" } },
                new JsonObject { ["tool"] = "verify", ["args"] = new JsonObject
                {
                    ["checks"] = new JsonArray(new JsonObject { ["element"] = new JsonObject { ["aid"] = "status" }, ["name"] = "save:batch run" }),
                    ["wait_ms"] = 3000,
                } }),
        });
        app.WaitEvent("save:batch run");
        Assert.DoesNotContain("\"ok\":false", r.ToJsonString());
    }

    [Fact]
    public void WaitAndVerifyOnTheStatusLabel()
    {
        s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["aid"] = "notes" }, ["action"] = "set_value", ["text"] = "wait" }));
        s.Ok("act", W(new JsonObject { ["target"] = new JsonObject { ["name"] = "Save", ["role"] = "Button" }, ["action"] = "invoke", ["verify"] = "none" }));
        s.Ok("wait", W(new JsonObject { ["element"] = new JsonObject { ["aid"] = "status", ["name"] = "save:wait" }, ["timeout_ms"] = 5000 }));
        var v = s.Ok("verify", W(new JsonObject { ["checks"] = new JsonArray(new JsonObject { ["element"] = new JsonObject { ["aid"] = "status" }, ["name"] = "save:wait" }) }));
        Assert.True((bool)v["ok"]);
        app.WaitEvent("save:wait");
    }

    [Fact]
    public void WindowOfANonAllowedProcessIsRefused()
    {
        var r = s.Call("read", new JsonObject { ["window"] = new JsonObject { ["process"] = "explorer.exe" } }, out bool err);
        Assert.True(err);
        // windows outside the allowlist are invisible to every tool
        Assert.Equal("window_not_found", (string)r["code"]);
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Tools: wait and close (part of the static partial class Uia, see Uia.cs)
static partial class Uia
{
    // ------------------------------------------------------------ Tool: wait

    public static JsonObject Wait(JsonObject a)
    {
        int tmo = Math.Min(a.Int("timeout_ms", 10000), 60000);
        var dl = new Deadline(tmo);
        bool gone = a.Bool("gone", false);
        int polls = 0;
        while (true)
        {
            polls++;
            Win w = null;
            ToolError err = null;
            try { w = Wins.Resolve(a["window"]); } catch (ToolError te) { err = te; }
            if (a["element"] == null)
            {
                if (!gone && w != null) return new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["ms"] = dl.Ms, ["polls"] = polls };
                if (gone && err?.Code == "window_not_found") return new JsonObject { ["met"] = true, ["ms"] = dl.Ms, ["polls"] = polls };
            }
            else if (gone && err?.Code == "window_not_found")
            {
                // the whole window is gone, and with it the element
                return new JsonObject { ["met"] = true, ["window_gone"] = true, ["ms"] = dl.Ms, ["polls"] = polls };
            }
            else if (w != null && Native.Responsive(w.H, 500))
            {
                List<(IUIAutomationElement e, int depth)> f = null;
                string trunc = null;
                try { f = Search(w, a["element"], new Deadline(1500), 1, out trunc); } catch (ToolError) { }
                if (!gone && f?.Count > 0)
                    return new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["element"] = Describe(Cached(f[0].e), NewRef(f[0].e, (long)w.H)), ["ms"] = dl.Ms, ["polls"] = polls };
                if (!gone && (f == null || f.Count == 0))
                {
                    JsonObject row = null;
                    try { if (NativeRow(w, a["element"]) is { } nr) row = new JsonObject { ["role"] = "ListItem", ["name"] = nr.name, ["native_row"] = nr.idx }; }
                    catch (ToolError te) when (te.Code == "ambiguous_target") { row = new JsonObject { ["role"] = "ListItem", ["candidates"] = te.Extra?["candidates"]?.DeepClone() }; }
                    if (row != null) return new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["element"] = row, ["ms"] = dl.Ms, ["polls"] = polls };
                }
                // gone only from a complete search: a search cut off by time proves nothing; rows that UIA does not expose
                // are checked natively
                if (gone && f != null && f.Count == 0 && trunc == null && !NativeRowPresent(w, a["element"]))
                    return new JsonObject { ["met"] = true, ["ms"] = dl.Ms, ["polls"] = polls };
            }
            if (dl.Over)
                throw new ToolError("wait_timeout", "Condition not met after " + tmo + " ms",
                    new JsonObject { ["windows_now"] = Wins.Listing(Wins.All(), 12), ["polls"] = polls });
            Thread.Sleep(250);
        }
    }

    // ------------------------------------------------------------ Tool: close (close a window politely)

    public static JsonObject Close(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        var before = Wins.All();
        string method;
        try
        {
            var root = auto.ElementFromHandle(w.H);
            var wp = Pat<IUIAutomationWindowPattern>(root, PT_Window);
            if (wp != null && Native.Responsive(w.H, 500)) { Fire(() => wp.Close()); method = "Window.Close"; }
            else { Native.PostMessage(w.H, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); method = "WM_CLOSE"; }
        }
        catch (Exception ex) when (ex is COMException || ex is ToolError) { Native.PostMessage(w.H, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); method = "WM_CLOSE"; }
        var v = WaitEffect(w, before, Math.Min(a.Int("verify_ms", 3000), 15000), () => Native.IsWindow(w.H) ? (bool?)null : true, null);
        bool open = Native.IsWindow(w.H) && Native.IsWindowVisible(w.H);
        if (open && v.Opened.Count == 0 && w.Cls == "#32770" && Native.GetDlgItem(w.H, 2 /* IDCANCEL */) == IntPtr.Zero)
        {
            // Message box without a Cancel button (Yes/No): the dialog manager ignores WM_CLOSE and the close box is
            // greyed (measured 26.11.2026). Only one of its buttons ends it; kraft does not choose one itself.
            var btns = new JsonArray();
            try
            {
                foreach (var n in Walk(Cached(Root(w)), 60, 2, 30, 0, new Deadline(800), out _).Skip(1))
                    if (Role(n.E) == "Button" && I(n.E, P_Ctl) == 50000 && S(n.E, P_Aid) is var id && id != "Close" && S(n.E, P_Name) != "")
                        btns.Add((JsonNode)S(n.E, P_Name));
            }
            catch { }
            throw new ToolError("close_refused", "The dialog cannot be closed (no Cancel button); answer it with one of its buttons via act invoke",
                new JsonObject { ["buttons"] = btns, ["method"] = method });
        }
        var res = new JsonObject { ["method"] = method, ["effect"] = open ? v.Effect : "window_closed" };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened, 6);
        if (open) res["hint"] = "Window is still open (confirmation prompt? check opened)";
        return res;
    }
}

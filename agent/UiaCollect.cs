using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// read with collect (part of the static partial class Uia, see Uia.cs)
static partial class Uia
{
    const int P_HasScroll = 30034, PT_Scroll = 10004;

    /// Virtualized lists (web pages that render only the visible rows): scroll to the first row, then down to the last,
    /// and join the rows seen on the way. Real case 14.12.2026: about 15 of over 300 rows in the tree, 22 to 44 rounds
    /// of scroll_into_view and read by hand.
    static JsonObject Collect(Win w, JsonObject a)
    {
        var role = a.Str("collect") ?? throw new ToolError("bad_args", "collect: role of the rows, e.g. \"ListItem\"");
        if (a["within"] == null) throw new ToolError("bad_args", "collect needs within: the list (ID from read/find or selector)");
        var dl = new Deadline(Math.Min(a.Int("timeout_ms", 30000), 60000));
        var list = One(w, a["within"], new Deadline((int)Math.Min(dl.Left, 8000)), out _, collectHints: true);
        List<(IUIAutomationElement e, string rid, string text)> visible()
        {
            var nodes = Walk(list, 3000, 40, 400, 0, dl, out _);
            var l = new List<(IUIAutomationElement, string, string)>();
            for (int i = 1; i < nodes.Count; i++)
                if (string.Equals(Role(nodes[i].E), role, StringComparison.OrdinalIgnoreCase)) l.Add((nodes[i].E, RidKey(nodes[i].E), RowText(nodes, i)));
            return l;
        }
        static string keyOf(List<(IUIAutomationElement e, string rid, string text)> v) => string.Join("\n", v.Select(x => x.text));
        // One step: the outermost row into view; if nothing moves, a page with the Scroll pattern of the list or a parent.
        // null = the list did not move (end reached)
        List<(IUIAutomationElement e, string rid, string text)> step(List<(IUIAutomationElement e, string rid, string text)> cur, bool down)
        {
            var k0 = keyOf(cur);
            foreach (var viaRow in new[] { true, false })
            {
                try
                {
                    if (viaRow)
                    {
                        if (Pat<IUIAutomationScrollItemPattern>((down ? cur[^1] : cur[0]).e, PT_ScrollItem) is not { } si) continue;
                        si.ScrollIntoView();
                    }
                    else
                    {
                        if (Scroller(list) is not { } sp) continue;
                        sp.Scroll(ScrollAmount.ScrollAmount_NoAmount, down ? ScrollAmount.ScrollAmount_LargeIncrement : ScrollAmount.ScrollAmount_LargeDecrement);
                    }
                }
                catch (COMException) { continue; }
                catch (InvalidOperationException) { continue; }
                var wait = new Deadline(700);
                while (!wait.Over && !dl.Over)
                {
                    Thread.Sleep(80);
                    var v = visible();
                    if (v.Count > 0 && keyOf(v) != k0) { Thread.Sleep(60); var v2 = visible(); return v2.Count > 0 ? v2 : v; }
                }
            }
            return null;
        }
        var now = visible();
        if (now.Count == 0)
            throw new ToolError("not_found", "no " + role + " inside the within element", new JsonObject { ["within"] = Describe(list) });
        int rounds = 0, gaps = 0;
        bool atTop = false;
        if (CurB(list, P_HasScroll) && Pat<IUIAutomationScrollPattern>(list, PT_Scroll) is { } listScroll)
            try { atTop = listScroll.CurrentVerticallyScrollable != 0 && listScroll.CurrentVerticalScrollPercent is >= 0.0 and <= 0.01; } catch { }
        if (!atTop)
            while (!dl.Over && step(now, false) is { } v) { now = v; rounds++; }
        bool fromTop = !dl.Over;
        var rows = now.Select(x => (x.rid, x.text)).ToList();
        while (!dl.Over && step(now, true) is { } v)
        {
            now = v; rounds++;
            Decide.MergeRows(rows, now.Select(x => (x.rid, x.text)).ToList(), out var gap);
            if (gap) gaps++;
        }
        var res = new JsonObject
        {
            ["window"] = w.ToJson(), ["collect"] = role, ["count"] = rows.Count, ["rows"] = new JsonArray(rows.Select(r => (JsonNode)r.text).ToArray()),
            ["gaps"] = gaps, ["rounds"] = rounds, ["truncated"] = dl.Over ? "time" : null, ["ms"] = dl.Ms,
        };
        if (dl.Over) res["hint"] = (fromTop ? "time limit reached before the last row" : "time limit reached while scrolling to the first row") + ": raise timeout_ms (max 60000)";
        else if (gaps > 0) res["hint"] = "between two scroll steps no row was seen twice: rows may be missing (gaps)";
        return res;
    }

    /// Text of a row: its name, or the names and values of the elements in it (secret fields stay masked).
    static string RowText(List<Node> nodes, int i)
    {
        var n = S(nodes[i].E, P_Name);
        if (n != "") return n;
        var l = new List<string>();
        void sub(int k)
        {
            foreach (var c in nodes[k].Kids)
            {
                var t = S(nodes[c].E, P_Name);
                if (t == "" && States(nodes[c].E).TryGetValue("value", out var v)) t = (string)v;
                if (!string.IsNullOrWhiteSpace(t)) { if (l.Count == 0 || l[^1] != t) l.Add(t); }
                else sub(c);
            }
        }
        sub(i);
        return string.Join(" | ", l);
    }

    /// Scroll pattern of the element or of the nearest parent that can scroll vertically.
    static IUIAutomationScrollPattern Scroller(IUIAutomationElement e)
    {
        var cur = e;
        for (int i = 0; i < 8 && cur != null; i++)
        {
            if (CurB(cur, P_HasScroll) && Pat<IUIAutomationScrollPattern>(cur, PT_Scroll) is { } sp)
            {
                try { if (sp.CurrentVerticallyScrollable != 0) return sp; } catch { }
            }
            try { cur = walker.GetParentElement(cur); } catch { return null; }
        }
        return null;
    }
}

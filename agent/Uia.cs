using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

static class J
{
    public static int Int(this JsonObject o, string k, int d) => o?[k] is JsonNode n ? n.GetValue<int>() : d;
    public static bool Bool(this JsonObject o, string k, bool d) => o?[k] is JsonNode n ? n.GetValue<bool>() : d;
    public static string Str(this JsonObject o, string k) => o?[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

class Deadline
{
    readonly Stopwatch sw = Stopwatch.StartNew();
    readonly int ms;
    public Deadline(int ms) { this.ms = ms; }
    public bool Over => sw.ElapsedMilliseconds >= ms;
    public long Ms => sw.ElapsedMilliseconds;
    public long Left => Math.Max(0, ms - sw.ElapsedMilliseconds);
}

class Node
{
    public IUIAutomationElement E;
    public int Depth, Parent = -1;
    public List<int> Kids = new();
    public bool More, Pending, DepthCut;
    public string Id, Err;
}

/// UIA3 core. Reading is always staged and bounded (never BuildUpdatedCache over the whole subtree),
/// operating via patterns or Win32 messages, then verifying the state.
static partial class Uia
{
    // Property-IDs (UIAutomationClient.h)
    const int P_Rid = 30000, P_Rect = 30001, P_Pid = 30002, P_Ctl = 30003, P_Name = 30005, P_Focus = 30008, P_Enabled = 30010,
        P_Aid = 30011, P_Cls = 30012, P_Pw = 30019, P_Hwnd = 30020, P_HasExpand = 30028, P_HasGrid = 30030,
        P_HasInvoke = 30031, P_HasScrollItem = 30035, P_HasSelItem = 30036, P_HasToggle = 30041, P_HasValue = 30043,
        P_HasWindow = 30044, P_Value = 30045, P_GridRows = 30062, P_Expand = 30070, P_Selected = 30079,
        P_Toggle = 30086, P_HasLegacy = 30090;
    const int PT_Invoke = 10000, PT_Value = 10002, PT_Expand = 10005, PT_Window = 10009, PT_SelItem = 10010,
        PT_Toggle = 10015, PT_ScrollItem = 10017, PT_Legacy = 10018;

    static readonly Dictionary<int, string> Roles = new()
    {
        [50000] = "Button", [50001] = "Calendar", [50002] = "CheckBox", [50003] = "ComboBox", [50004] = "Edit",
        [50005] = "Hyperlink", [50006] = "Image", [50007] = "ListItem", [50008] = "List", [50009] = "Menu",
        [50010] = "MenuBar", [50011] = "MenuItem", [50012] = "ProgressBar", [50013] = "RadioButton",
        [50014] = "ScrollBar", [50015] = "Slider", [50016] = "Spinner", [50017] = "StatusBar", [50018] = "Tab",
        [50019] = "TabItem", [50020] = "Text", [50021] = "ToolBar", [50022] = "ToolTip", [50023] = "Tree",
        [50024] = "TreeItem", [50025] = "Custom", [50026] = "Group", [50027] = "Thumb", [50028] = "DataGrid",
        [50029] = "DataItem", [50030] = "Document", [50031] = "SplitButton", [50032] = "Window", [50033] = "Pane",
        [50034] = "Header", [50035] = "HeaderItem", [50036] = "Table", [50037] = "TitleBar", [50038] = "Separator",
        [50039] = "SemanticZoom", [50040] = "AppBar",
    };

    static CUIAutomation8 auto;
    static IUIAutomationCacheRequest cr;
    static IUIAutomationTreeWalker walker, rawWalker;
    static object notSup;

    public static void Init()
    {
        auto = new CUIAutomation8();
        // Hard limit per COM call into a program (default would be 20 s): hanging providers do not block.
        ((IUIAutomation2)auto).TransactionTimeout = Config.UiaTransactionMs;
        ((IUIAutomation2)auto).ConnectionTimeout = Config.UiaConnectionMs;
        notSup = auto.ReservedNotSupportedValue;
        walker = auto.ControlViewWalker;
        rawWalker = auto.RawViewWalker;
        cr = auto.CreateCacheRequest();
        foreach (var p in new[] { P_Rid, P_Rect, P_Pid, P_Ctl, P_Name, P_Focus, P_Enabled, P_Aid, P_Cls, P_Pw, P_Hwnd,
                     P_HasExpand, P_HasGrid, P_HasInvoke, P_HasScrollItem, P_HasSelItem, P_HasToggle, P_HasValue,
                     P_HasWindow, P_Value, P_GridRows, P_Expand, P_Selected, P_Toggle, P_HasLegacy })
            cr.AddProperty(p);
        cr.TreeScope = TreeScope.TreeScope_Element;
        cr.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
    }

    // ------------------------------------------------------------ References (short IDs from read/find)

    static readonly object refGate = new();
    static readonly Dictionary<string, (IUIAutomationElement e, long hwnd)> refs = new();
    static int refCounter;

    static string NewRef(IUIAutomationElement e, long hwnd)
    {
        lock (refGate)
        {
            if (refs.Count > 20000) refs.Clear();
            var id = "e" + (++refCounter);
            refs[id] = (e, hwnd);
            return id;
        }
    }

    static void DropRefs(long hwnd)
    {
        lock (refGate)
            foreach (var k in refs.Where(kv => kv.Value.hwnd == hwnd).Select(kv => kv.Key).ToList()) refs.Remove(k);
    }

    static IUIAutomationElement FromRef(string id, out long hwnd)
    {
        lock (refGate)
        {
            if (!refs.TryGetValue(id, out var r))
                throw new ToolError("stale_ref", "Reference " + id + " unknown (a new read/find of the window invalidates old IDs)");
            hwnd = r.hwnd;
            try { _ = r.e.CurrentProcessId; }
            catch { throw new ToolError("stale_ref", "Element " + id + " no longer exists"); }
            return r.e;
        }
    }

    // ------------------------------------------------------------ Helpers

    static object Get(IUIAutomationElement e, int p)
    {
        try { var v = e.GetCachedPropertyValue(p); return ReferenceEquals(v, notSup) ? null : v; }
        catch { return null; }
    }

    static string S(IUIAutomationElement e, int p) => Get(e, p) as string ?? "";
    static bool B(IUIAutomationElement e, int p) => Get(e, p) is bool b && b;
    static int I(IUIAutomationElement e, int p, int d = -1) => Get(e, p) is int i ? i : d;
    static string Role(IUIAutomationElement e) => Roles.TryGetValue(I(e, P_Ctl), out var r) ? r : "Ctl" + I(e, P_Ctl);

    static IUIAutomationElement Cached(IUIAutomationElement e)
    {
        try { return e.BuildUpdatedCache(cr); } catch (COMException ex) { throw Com(ex, "BuildUpdatedCache"); }
    }

    public static ToolError FromCom(COMException ex, string what) => Com(ex, what);

    static ToolError Com(COMException ex, string what)
    {
        var hr = (uint)ex.HResult;
        var code = hr == 0x80131505 ? "uia_timeout" : hr == 0x80040201 ? "element_gone" : "uia_error";
        return new ToolError(code, what + ": 0x" + hr.ToString("X8") + " " + ex.Message +
            (code == "uia_timeout" ? " (read with native:true lists the Win32 controls without UIA)" : ""));
    }

    static void Guard(Win w)
    {
        if (!Native.Responsive(w.H))
            throw new ToolError("app_hung", "Program not responding (IsHungAppWindow/WM_NULL > 1 s); no UIA access so it does not crash");
        if (Server.Poisoned(w.H))
            throw new ToolError("window_cooldown", "Window just had a timeout; 60 s pause for UIA access. read with native:true lists its Win32 controls without UIA");
    }

    static JsonObject Describe(IUIAutomationElement e, string id = null)
    {
        var o = new JsonObject { ["role"] = Role(e), ["name"] = S(e, P_Name) };
        if (id != null) o["id"] = id;
        var aid = S(e, P_Aid); if (aid != "") o["aid"] = aid;
        var cls = S(e, P_Cls); if (cls != "") o["class"] = cls;
        foreach (var kv in States(e)) o[kv.Key] = kv.Value;
        return o;
    }

    // Elements a secret was written into: their value is never returned again (even if not a password field)
    static readonly HashSet<string> secretFields = new();

    static string RidKey(IUIAutomationElement e) =>
        Get(e, P_Rid) is int[] r ? string.Join(".", r) : null;

    static bool IsSecret(IUIAutomationElement e)
    {
        if (B(e, P_Pw)) return true;
        var k = RidKey(e);
        lock (secretFields) return k != null && secretFields.Contains(k);
    }

    static Dictionary<string, JsonNode> States(IUIAutomationElement e)
    {
        var d = new Dictionary<string, JsonNode>();
        if (Get(e, P_Enabled) is bool en && !en) d["enabled"] = false;
        if (B(e, P_HasToggle)) d["toggle"] = I(e, P_Toggle) switch { 0 => "off", 1 => "on", 2 => "mixed", _ => "?" };
        if (B(e, P_HasExpand)) d["expand"] = I(e, P_Expand) switch { 0 => "collapsed", 1 => "expanded", 2 => "partial", 3 => "leaf", _ => "?" };
        if (B(e, P_HasSelItem)) d["selected"] = B(e, P_Selected);
        if (B(e, P_HasValue))
        {
            if (IsSecret(e)) d["value"] = "***";
            else { var v = S(e, P_Value); if (v != "") d["value"] = v.Length > 200 ? v[..200] + "…" : v; }
        }
        return d;
    }

    static string Pats(IUIAutomationElement e)
    {
        var l = new List<string>();
        if (B(e, P_HasInvoke)) l.Add("inv");
        if (B(e, P_HasToggle)) l.Add("tog");
        if (B(e, P_HasExpand)) l.Add("exp");
        if (B(e, P_HasSelItem)) l.Add("sel");
        if (B(e, P_HasValue)) l.Add("val");
        if (B(e, P_HasWindow)) l.Add("win");
        return l.Count == 0 ? "" : " {" + string.Join(",", l) + "}";
    }

    static string Line(Node n, bool rects)
    {
        var e = n.E;
        var sb = new StringBuilder();
        sb.Append(' ', n.Depth * 2).Append(n.Id).Append(' ').Append(Role(e));
        var name = S(e, P_Name);
        if (name != "") sb.Append(" \"").Append(name.Length > 120 ? name[..120] + "…" : name.Replace("\n", " ")).Append('"');
        var aid = S(e, P_Aid);
        if (aid != "" && aid.Length < 60) sb.Append(" #").Append(aid);
        var role = Role(e);
        if (aid == "" && (role == "Pane" || role == "Custom" || role == "Window" || role == "Group")) { var c = S(e, P_Cls); if (c != "") sb.Append(" .").Append(c); }
        foreach (var kv in States(e))
        {
            if (kv.Key == "value") sb.Append(" =\"").Append(kv.Value.ToString().Replace("\n", " ")).Append('"');
            else if (kv.Key == "enabled") sb.Append(" (disabled)");
            else if (kv.Key == "selected") { if ((bool)kv.Value) sb.Append(" (selected)"); }
            else sb.Append(" (").Append(kv.Value).Append(')');
        }
        if (B(e, P_Focus)) sb.Append(" (focus)");
        if (B(e, P_HasGrid) && Get(e, P_GridRows) is int rows) sb.Append(" [rows=").Append(rows).Append(']');
        sb.Append(Pats(e));
        if (n.More) sb.Append(" [+more children]");
        if (n.Pending || n.DepthCut) sb.Append(" [not read]");
        if (n.Err != null) sb.Append(" [error ").Append(n.Err).Append(']');
        if (rects && Get(e, P_Rect) is double[] r && r.Length == 4)
            sb.Append(" @").Append((int)r[0]).Append(',').Append((int)r[1]).Append(',').Append((int)r[2]).Append(',').Append((int)r[3]);
        return sb.ToString();
    }

    // ------------------------------------------------------------ bounded traversal (breadth-first)

    static List<Node> Walk(IUIAutomationElement root, int maxEl, int maxDepth, int maxKids, int offset, Deadline dl,
                           out string trunc, Func<IUIAutomationElement, bool> stopAt = null, Func<IUIAutomationElement, bool> noDescend = null,
                           IUIAutomationTreeWalker tw = null)
    {
        tw ??= walker;
        var nodes = new List<Node> { new() { E = root, Depth = 0 } };
        var q = new Queue<int>();
        q.Enqueue(0);
        trunc = null;
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            var n = nodes[i];
            if (n.Depth >= maxDepth) { n.DepthCut = true; continue; }
            if (i > 0 && noDescend != null && noDescend(n.E)) { n.Pending = true; continue; }
            if (dl.Over) { trunc = "time"; n.Pending = true; break; }
            IUIAutomationElement c;
            try { c = tw.GetFirstChildElementBuildCache(n.E, cr); }
            catch (COMException ex) { n.Err = "0x" + ((uint)ex.HResult).ToString("X8"); continue; }
            int k = 0, skip = i == 0 ? offset : 0;
            while (c != null)
            {
                if (dl.Over) { trunc = "time"; break; }
                if (nodes.Count >= maxEl) { trunc = "elements"; n.More = true; break; }
                if (skip > 0) { skip--; }
                else
                {
                    if (k >= maxKids) { n.More = true; break; }
                    nodes.Add(new Node { E = c, Depth = n.Depth + 1, Parent = i });
                    n.Kids.Add(nodes.Count - 1);
                    q.Enqueue(nodes.Count - 1);
                    k++;
                    if (stopAt != null && stopAt(c)) { trunc = "found"; return nodes; }
                }
                try { c = tw.GetNextSiblingElementBuildCache(c, cr); }
                catch (COMException ex) { n.Err = "0x" + ((uint)ex.HResult).ToString("X8"); break; }
            }
            if (trunc != null) break;
        }
        foreach (var i in q) nodes[i].Pending = true;
        return nodes;
    }

    static IUIAutomationElement Root(Win w)
    {
        try { return auto.ElementFromHandleBuildCache(w.H, cr); }
        catch (COMException ex) { throw Com(ex, "ElementFromHandle"); }
    }

    // ------------------------------------------------------------ Tool: read

    public static JsonObject Read(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        if (a.Bool("native", false)) return NativeRead(w, a.Int("max_elements", 400));
        if (PendingCall(w.Pid))
        {
            // UIA would only time out (and block the window for 60 s): give the Win32 view at once
            var nr = NativeRead(w, a.Int("max_elements", 400));
            nr["pending_call"] = true;
            nr["hint"] = "UIA to this program is blocked: an earlier act invoke has not returned (its click opened a modal dialog). " +
                         "Win32 view without UIA; act invoke on a button of that dialog by name works without UIA";
            return nr;
        }
        Guard(w);
        int maxEl = a.Int("max_elements", 400), maxDepth = a.Int("max_depth", 30), maxKids = a.Int("max_children", 40);
        int tmo = Math.Min(a.Int("timeout_ms", 4000), 20000), offset = a.Int("offset", 0);
        var dl = new Deadline(tmo);
        IUIAutomationElement root;
        bool whole = a["within"] == null;
        bool web = whole && WebRoots(w, dl).Count > 0;   // Chromium: switch on web content accessibility first
        if (whole) root = Root(w);
        else root = Cached(One(w, a["within"], dl, out _));
        var nodes = Walk(root, maxEl, maxDepth, maxKids, offset, dl, out var trunc, tw: a.Str("view") == "raw" ? rawWalker : walker);
        if (whole) DropRefs((long)w.H);
        foreach (var n in nodes) n.Id = NewRef(n.E, (long)w.H);
        var sb = new StringBuilder();
        bool rects = a.Bool("rects", false);
        int nativeRows = 0;
        void emit(int i)
        {
            var line = Line(nodes[i], rects);
            var ni = nodes[i];
            if (ni.Parent >= 0 && FieldRoles.Contains(Role(ni.E)) && Get(ni.E, P_Rect) is double[] fr && fr.Length == 4)
            {
                var lb = Decide.LabelFromLayout(fr, nodes[ni.Parent].Kids.Select(k => nodes[k]).Where(k => Role(k.E) == "Text").Select(k => (S(k.E, P_Name), Get(k.E, P_Rect) as double[])));
                if (Decide.LabelDiffers(lb, S(ni.E, P_Name))) line += " label=\"" + (lb.Length > 60 ? lb[..60] + "…" : lb) + "\"";
            }
            var n = nodes[i];
            if (Role(n.E) == "ComboBox" && NativeHwnd(n.E) is var ch && ch != IntPtr.Zero && IsComboClass(Native.Class(ch)))
            {
                // Entries natively and complete: the UIA list below is cut at max_children (real case 27.11.2026: 40 of 60
                // minutes, taken for a program bug)
                int cn = Native.ComboCount(ch);
                if (cn > 0)
                {
                    var ents = Enumerable.Range(0, Math.Min(cn, 300)).Select(x => Native.ComboItem(ch, x) ?? "?");
                    line += " items=" + cn + "\n" + new string(' ', (n.Depth + 1) * 2) + "[entries natively, complete" + (cn > 300 ? " up to 300" : "") + ": " + string.Join(" | ", ents) + "]";
                }
            }
            sb.Append(line).Append('\n');
            foreach (var k in nodes[i].Kids) emit(k);
            if (Role(n.E) == "List" && !n.Kids.Any(k => Role(nodes[k].E) == "ListItem"))
            {
                var h = NativeHwnd(n.E);
                if (h != IntPtr.Zero && Native.Class(h) == "SysListView32")
                {
                    var rows = Native.ListViewRows(h, offset, maxKids, out int total);
                    if (total < 0)
                        sb.Append(new string(' ', (n.Depth + 1) * 2)).Append("[UIA exposes no rows and the list did not answer natively (program busy or hung)]\n");
                    if (total > 0)
                    {
                        var ind = new string(' ', (n.Depth + 1) * 2);
                        sb.Append(ind).Append("[read natively: UIA exposes no rows, ").Append(total).Append(" rows; target via {role:ListItem,name}]\n");
                        for (int r = 0; r < rows.Count; r++)
                            sb.Append(ind).Append("Row ").Append(offset + r).Append(": ").Append(string.Join(" | ", rows[r].Select(x => (x ?? "").Trim()))).Append('\n');
                        if (total > offset + rows.Count) sb.Append(ind).Append("[+").Append(total - offset - rows.Count).Append(" more, offset]\n");
                        nativeRows += rows.Count;
                    }
                }
            }
        }
        emit(0);
        var res = new JsonObject
        {
            ["window"] = w.ToJson(), ["elements"] = nodes.Count, ["truncated"] = trunc, ["ms"] = dl.Ms,
            ["tree"] = sb.ToString(),
        };
        if (nativeRows > 0) res["native_rows"] = nativeRows;
        if (trunc != null || nodes.Any(n => n.More))
            res["hint"] = "Read was truncated. Target a subtree: read {within:\"<id>\"}; page through long lists with offset; " +
                             "limits: max_elements, max_children, max_depth, timeout_ms" +
                             (web ? "; browser window: the page alone with read {within:{role:\"Document\",index:0}}" : "");
        if (a.Str("format") == "json")
        {
            var arr = new JsonArray();
            foreach (var n in nodes)
            {
                var d = Describe(n.E, n.Id);
                d["depth"] = n.Depth;
                if (Get(n.E, P_Rect) is double[] r && r.Length == 4) d["rect"] = new JsonArray((int)r[0], (int)r[1], (int)r[2], (int)r[3]);
                arr.Add(d);
            }
            res["list"] = arr;
        }
        return res;
    }

    /// Win32 child windows of a window without any UIA call: class, control ID, text, state, combo box entries.
    /// For dialogs whose UIA provider hangs (real case 26.11.2026: WinForms dialog, uia_timeout five times in a row,
    /// only screenshot and close worked). Texts of password fields are not read.
    static JsonObject NativeRead(Win w, int max)
    {
        var sb = new StringBuilder();
        int n = 0;
        foreach (var h in Native.Descendants(w.H))
        {
            if (n >= max) { sb.Append("[+more, max_elements]\n"); break; }
            if (!Native.IsWindowVisible(h)) continue;
            n++;
            var cls = Native.Class(h);
            int id = Native.GetDlgCtrlID(h);
            int depth = 0;
            for (var p = Native.GetParent(h); p != IntPtr.Zero && p != w.H && depth < 20; p = Native.GetParent(p)) depth++;
            long style = (long)Native.GetWindowLongPtr(h, -16);
            bool pw = cls.Contains("Edit", StringComparison.OrdinalIgnoreCase) && (style & 0x20 /* ES_PASSWORD */) != 0;
            var txt = pw ? "***" : Native.GetText(h, 300) ?? "";
            Native.GetWindowRect(h, out var r);
            sb.Append(' ', depth * 2).Append(cls).Append(" #").Append(id);
            if (txt != "") sb.Append(" \"").Append(txt.Replace("\r", " ").Replace("\n", " ")).Append('"');
            if (!Native.IsWindowEnabled(h)) sb.Append(" (disabled)");
            sb.Append(" @").Append(r.Left).Append(',').Append(r.Top).Append(',').Append(r.Right - r.Left).Append(',').Append(r.Bottom - r.Top);
            if (cls.Contains("COMBOBOX", StringComparison.OrdinalIgnoreCase) || cls == "ComboBox")
            {
                int cn = Native.ComboCount(h);
                if (cn > 0) sb.Append(" items=").Append(cn).Append(": ").Append(string.Join(" | ", Enumerable.Range(0, Math.Min(cn, 50)).Select(i => Native.ComboItem(h, i) ?? "?")));
            }
            sb.Append('\n');
        }
        return new JsonObject
        {
            ["window"] = w.ToJson(), ["elements"] = n, ["native"] = true, ["tree"] = sb.ToString(),
            ["hint"] = "Win32 view without UIA (class #control-ID \"text\" @screen rect). act invoke on a push button by name or " +
                       "aid (control ID) works without UIA when UIA is blocked; other actions need UIA; close works without it",
        };
    }

    // ------------------------------------------------------------ Selectors

    static bool Match(IUIAutomationElement e, JsonObject s)
    {
        if (s.Str("name") is string nm && Wins.Norm(S(e, P_Name)) != Wins.Norm(nm)) return false;
        if (s.Str("name_contains") is string nc && !S(e, P_Name).Contains(nc, StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Str("aid") is string aid && S(e, P_Aid) != aid) return false;
        if (s.Str("role") is string role && !string.Equals(Role(e), role, StringComparison.OrdinalIgnoreCase)) return false;
        if (s.Str("class") is string cls && S(e, P_Cls) != cls) return false;
        return true;
    }

    static readonly HashSet<string> ListRoles = new() { "List", "DataGrid", "Table" };
    static readonly HashSet<string> RowRoles = new(StringComparer.OrdinalIgnoreCase) { "ListItem", "DataItem", "HeaderItem", "Text", "Edit", "CheckBox", "Image", "Hyperlink" };

    /// Selector: "e12" (ID from read/find) or {name|name_contains|aid|role|class, index, within, ref}.
    /// Stage 1 does not descend into lists/tables (event list with thousands of rows); stage 2 only runs if stage 1 found nothing
    /// or the requested role is a row role.
    static List<(IUIAutomationElement e, int depth)> Search(Win w, JsonNode sel, Deadline dl, int need, out string trunc)
    {
        trunc = null;
        if (sel is JsonValue v && v.TryGetValue<string>(out var rid)) return new() { (FromRefChecked(rid), 0) };
        var s = sel as JsonObject ?? throw new ToolError("bad_args", "Selector must be \"e12\" or an object");
        if (s.Str("ref") is string r2) return new() { (FromRefChecked(r2), 0) };
        if (s.Count == 0 || (s.Count == 1 && s["index"] != null)) throw new ToolError("bad_args", "empty selector");
        IUIAutomationElement root = s["within"] != null ? Scope(w, s["within"], dl) : Root(w);
        bool rowTarget = s.Str("role") is string rr && RowRoles.Contains(rr);
        if (s["within"] != null && NativeListRows(root, s, dl, need) is { } rowsFound) return rowsFound;
        var found = new List<(IUIAutomationElement, int)>();
        var seen = new HashSet<string>();
        Func<IUIAutomationElement, bool> stop = e =>
        {
            if (Match(e, s) && (RidKey(e) is not string k || seen.Add(k))) found.Add((e, 0));
            return found.Count >= need;
        };
        // Chromium: web content first (see WebRoots), then the whole window without descending into the web roots again
        var web = s["within"] == null ? WebRoots(w, dl) : new();
        var webH = web.Select(x => (long)NativeHwnd(x)).Where(x => x != 0).ToHashSet();
        string t = null, tr = null;
        void pass(Func<IUIAutomationElement, bool> nd)
        {
            foreach (var wr in web)
            {
                if (found.Count >= need || dl.Over || stop(wr)) return;
                Walk(wr,s.Int("max_elements", 3000), 40, s.Int("max_children", 400), 0, dl, out t, stop, nd);
                if (t != null && t != "found") tr = t;
            }
            if (found.Count >= need || dl.Over) return;
            Walk(root, s.Int("max_elements", 3000), 40, s.Int("max_children", 400), 0, dl, out t, stop,
                 e => (nd != null && nd(e)) || (webH.Count > 0 && webH.Contains((long)I(e, P_Hwnd, 0))));
            tr = t == "found" ? null : t ?? tr;
        }
        if (!rowTarget) pass(e => ListRoles.Contains(Role(e)));
        if (found.Count == 0 && !dl.Over) pass(null);
        trunc = tr;
        if (s["within"] == null && Match(root, s) && !found.Any(f => auto.CompareElements(f.Item1, root) != 0)) found.Insert(0, (root, 0));
        return found;
    }

    // ------------------------------------------------------------ Chromium web content (Edge, Chrome, Electron)

    static readonly HashSet<IntPtr> webWarm = new();

    /// UIA roots of the visible web pages of a Chromium window (one per Chrome_RenderWidgetHostHWND).
    /// Chromium switches on accessibility for web content only on the first UIA access to the renderer window and fills
    /// the tree asynchronously; until then the page has no children. Measured (Windows 11, Edge, certificate warning
    /// page): the first find saw only the browser UI, the second one also the page buttons. Therefore wait
    /// once per renderer window (at most waitMs) until the page has children. The web roots are searched first: breadth-first
    /// search through the browser UI (tabs, toolbar, favourites) ran out of time in a slow VM before it reached the page.
    static List<IUIAutomationElement> WebRoots(Win w, Deadline dl, int waitMs = 3000)
    {
        var l = new List<IUIAutomationElement>();
        if (w.Cls != "Chrome_WidgetWin_1") return l;
        foreach (var h in Native.ChildrenOfClass(w.H, "Chrome_RenderWidgetHostHWND"))
        {
            IUIAutomationElement r;
            try { r = auto.ElementFromHandleBuildCache(h, cr); } catch { continue; }
            bool warm;
            lock (webWarm) warm = webWarm.Contains(h);
            if (!warm)
            {
                var wait = new Deadline(waitMs);
                bool done = false;
                while (!dl.Over && !wait.Over)
                {
                    try { if (walker.GetFirstChildElement(r) != null) { done = true; break; } } catch { done = true; break; }
                    Thread.Sleep(100);
                }
                // warm = page has content or the full wait elapsed (empty page); not when only the caller's deadline ran out
                if (done || wait.Over) lock (webWarm) { if (webWarm.Count > 500) webWarm.Clear(); webWarm.Add(h); }
            }
            l.Add(r);
        }
        return l;
    }

    static IUIAutomationElement FromRefChecked(string id)
    {
        var e = Cached(FromRef(id, out _));
        if (!Config.Allowed(Native.ProcName(I(e, P_Pid, 0))))
            throw new ToolError("not_allowed", "Element belongs to a process outside the allowlist");
        return e;
    }

    /// The last One() took a single match from a search that was cut off: a second match may exist behind the limit.
    [ThreadStatic] static bool LastOneUnconfirmed;

    static IUIAutomationElement One(Win w, JsonNode sel, Deadline dl, out string id)
    {
        int index = (sel as JsonObject)?.Int("index", -1) ?? -1;
        var found = Search(w, sel, dl, index >= 0 ? index + 1 : 2, out var trunc);
        LastOneUnconfirmed = index < 0 && found.Count == 1 && trunc != null;
        if (index >= 0)
        {
            if (found.Count > index) { id = NewRef(found[index].e, (long)w.H); return found[index].e; }
        }
        else if (found.Count == 1) { id = NewRef(found[0].e, (long)w.H); return found[0].e; }
        else if (found.Count > 1)
        {
            var c = new JsonArray();
            foreach (var f in found) c.Add(Describe(f.e, NewRef(f.e, (long)w.H)));
            throw new ToolError("ambiguous_target", "Selector matches multiple elements: use index or more specific fields (role, aid, within)",
                new JsonObject { ["candidates"] = c });
        }
        var extra = new JsonObject { ["selector"] = sel?.DeepClone() };
        if (trunc != null) extra["truncated"] = trunc;
        // With within: say which element was the scope, and for lists what is selected there now
        // (real case: the row was not found, a follow-up action then hit the row that was still selected).
        if (sel is JsonObject so && so["within"] != null && LastScope is { } sc)
        {
            try
            {
                var scd = Describe(sc.e, NewRef(sc.e, (long)w.H));
                if (sc.unconfirmed) scd["unique"] = "not confirmed (scope search truncated by time)";
                extra["within"] = scd;
                var lv = NativeHwnd(sc.e);
                if (lv != IntPtr.Zero && Native.Class(lv) == "SysListView32") extra["list"] = ListState(lv);
            }
            catch { }
        }
        throw new ToolError("not_found", (sel is JsonObject s2 && s2["within"] != null ? "Element not found in the within scope" : "Element not found") +
            (trunc != null ? " (search truncated: " + trunc + ")" : ""), extra);
    }

    // ------------------------------------------------------------ within: scope of a search

    /// Scope of the current search (for error details). Per thread: each tool call runs on its own worker thread.
    [ThreadStatic] static (IUIAutomationElement e, bool unconfirmed)? LastScope;
    /// Scopes already resolved during one act/menu call (Ready retries): key = window + selector JSON.
    [ThreadStatic] static Dictionary<string, (IUIAutomationElement e, bool unconfirmed)> scopeMemo;

    /// Resolve a within selector. It must name exactly one element; the search gets its own share of the time so that
    /// the target search after it still has time (measured 25.11.2026 in an MFC program: resolving the scope by aid took
    /// 2.2 s of the 4 s per attempt, the row search then ran out of time and reported only "not_found").
    static IUIAutomationElement Scope(Win w, JsonNode within, Deadline dl)
    {
        var key = (long)w.H + "|" + within.ToJsonString();
        if (scopeMemo != null && scopeMemo.TryGetValue(key, out var memo))
        {
            try { var e0 = Cached(memo.e); LastScope = memo; return e0; } catch (ToolError) { scopeMemo.Remove(key); }
        }
        LastScope = null;
        int index = (within as JsonObject)?.Int("index", -1) ?? -1;
        List<(IUIAutomationElement e, int depth)> found;
        string trunc;
        // own share of the remaining time: the target search inside the scope needs the rest
        var sdl = new Deadline(Decide.ScopeMs(dl.Left));
        if (within is JsonValue) found = Search(w, within, sdl, 1, out trunc);
        else found = Search(w, within, sdl, index >= 0 ? index + 1 : 2, out trunc);
        var sr = Decide.Scope(found.Count, index, trunc != null, within is JsonValue);
        if (sr.Error == "ambiguous_within")
        {
            var c = new JsonArray();
            foreach (var f in found) c.Add(Describe(f.e, NewRef(f.e, (long)w.H)));
            throw new ToolError("ambiguous_within", "within matches several elements: make it unique (index, role, class, or an ID from read/find)",
                new JsonObject { ["within"] = within.DeepClone(), ["candidates"] = c });
        }
        if (sr.Error == "unconfirmed")
            // One match, but the search stopped before it could rule out a second one: do not act on it. The caller's
            // retry (act/menu) gives the next attempt all remaining time.
            throw new ToolError("not_found", "within scope not confirmed unique (search truncated: " + trunc + "); nothing was executed. " +
                "Make within more specific (role, class, index) or raise timeout_ms",
                new JsonObject { ["missing"] = "within", ["within"] = within.DeepClone(), ["truncated"] = trunc, ["unconfirmed"] = true,
                                 ["candidates"] = new JsonArray(Describe(found[0].e, NewRef(found[0].e, (long)w.H))) });
        if (sr.Error != null)
            throw new ToolError("not_found", "within scope not found" + (trunc != null ? " (search truncated: " + trunc + ")" : ""),
                new JsonObject { ["missing"] = "within", ["within"] = within.DeepClone(), ["truncated"] = trunc });
        var pick = found[sr.Pick].e;
        bool unconfirmed = sr.Unconfirmed;
        var res = (Cached(pick), unconfirmed);
        LastScope = res;
        if (scopeMemo != null) scopeMemo[key] = res;
        return res.Item1;
    }

    /// Fast, complete row lookup in a Win32 list view scope: row texts natively (first column), then the UIA row element
    /// by its AutomationId "ListViewItem-<index>" (one call). The UIA walk over a list with ~120 rows and their
    /// columns took longer than 5 s in an MFC program (measured 25.11.2026), so the ambiguity check never finished.
    /// null = not applicable (other selector fields, no list view, rows not readable): the normal search runs.
    static List<(IUIAutomationElement e, int depth)> NativeListRows(IUIAutomationElement scope, JsonObject s, Deadline dl, int need)
    {
        if (s.Str("aid") != null || s.Str("class") != null) return null;
        if (s.Str("role") is string role && !string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase)) return null;
        string nm = s.Str("name"), nc = s.Str("name_contains");
        if (nm == null && nc == null) return null;
        var lv = NativeHwnd(scope);
        if (lv == IntPtr.Zero || Native.Class(lv) != "SysListView32") return null;
        // more than 5000 rows would not be read completely: then the ambiguity check is not sure, take the UIA walk
        if (!Native.TrySend(lv, Native.LVM_GETITEMCOUNT, 0, 0, 1000, out var cnt) || (int)(long)cnt > 5000) return null;
        var rows = Native.ListViewRows(lv, 0, 5000, out int total, cols: 1);
        if (total <= 0 || total > 5000 || rows.Count != total || dl.Over) return null;
        var found = new List<(IUIAutomationElement, int)>();
        for (int i = 0; i < rows.Count; i++)
        {
            var c0 = rows[i][0] ?? "";
            bool m = nm != null ? RowNameMatches(c0, nm) : c0.Contains(nc, StringComparison.OrdinalIgnoreCase);
            if (!m) continue;
            IUIAutomationElement el;
            try
            {
                var cond = auto.CreatePropertyCondition(P_Aid, "ListViewItem-" + i);
                el = scope.FindFirstBuildCache(TreeScope.TreeScope_Children, cond, cr);
            }
            catch { return null; }
            if (el == null) return null;   // other proxy: take the UIA walk
            found.Add((el, 1));
            if (found.Count >= need) break;   // enough to decide (one, index, or ambiguous)
            if (dl.Over) return null;
        }
        return found;
    }

    static bool RowNameMatches(string native, string want) => Decide.Norm(native) == Decide.Norm(want);

    /// Rows and current selection of a list view (for error details and the select result).
    static JsonObject ListState(IntPtr lv)
    {
        var o = new JsonObject { ["rows"] = Native.TrySend(lv, Native.LVM_GETITEMCOUNT, 0, 0, 1000, out var cnt) ? (JsonNode)(int)(long)cnt : null };
        var sel = new JsonArray();
        foreach (var i in Native.ListViewSelected(lv, 5))
        {
            var r = Native.ListViewRows(lv, i, 1, out _, cols: 1);
            sel.Add(r.Count > 0 ? (JsonNode)(r[0][0] ?? "") : (JsonNode)("#" + i));
        }
        o["selected"] = sel;
        return o;
    }

    /// Find a row of a Win32 list natively by name (first column) when UIA does not expose it.
    static (IntPtr lv, int idx, string name)? NativeRow(Win w, JsonNode sel)
    {
        if (sel is not JsonObject s) return null;
        // with within the search already read list views in the scope natively; never fall back to another list
        if (s["within"] != null) return null;
        var role = s.Str("role");
        if (role != null && !string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase)) return null;
        string nm = s.Str("name"), nc = s.Str("name_contains");
        if (nm == null && nc == null) return null;
        // without index the row must be unique, as for One (ambiguous_target), not silently the first of several
        int index = s.Int("index", -1);
        var hits = new List<(IntPtr lv, int idx, string name)>();
        foreach (var lv in Native.ChildrenOfClass(w.H, "SysListView32"))
        {
            var rows = Native.ListViewRows(lv, 0, 5000, out _);
            for (int i = 0; i < rows.Count; i++)
            {
                var c0 = rows[i][0] ?? "";
                bool m = nm != null ? Wins.Norm(c0) == Wins.Norm(nm) : c0.Contains(nc, StringComparison.OrdinalIgnoreCase);
                if (!m) continue;
                hits.Add((lv, i, c0));
                if (index >= 0 && hits.Count > index) return hits[index];
                if (index < 0 && hits.Count > 5) break;
            }
        }
        if (index < 0 && hits.Count > 1)
        {
            var c = new JsonArray();
            foreach (var h in hits) c.Add(new JsonObject { ["role"] = "ListItem", ["name"] = h.name, ["native_row"] = h.idx });
            throw new ToolError("ambiguous_target", "Selector matches multiple rows (read natively): use index or a more specific name",
                new JsonObject { ["candidates"] = c });
        }
        return index < 0 && hits.Count == 1 ? hits[0] : null;
    }

    static bool NativeRowPresent(Win w, JsonNode sel)
    {
        try { return NativeRow(w, sel) != null; }
        catch (ToolError te) when (te.Code == "ambiguous_target") { return true; }
    }

    static bool NativeRowSelect(IntPtr lv, int idx)
    {
        const uint SEL = 0x2, FOC = 0x1;
        if (!Native.ListViewSetState(lv, -1, 0, SEL) || !Native.ListViewSetState(lv, idx, SEL | FOC, SEL | FOC)) return false;
        Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000);
        var dl = new Deadline(1500);
        while (!dl.Over) { if (((long)Native.Send(lv, Native.LVM_GETITEMSTATE, idx, SEL, 1000) & SEL) != 0) return true; Thread.Sleep(40); }
        return false;
    }

    /// Enabled? Items in a Win32 tree/list have no disabled state of their own; the UIA proxy still reports them as disabled
    /// on Server 2022 (20348) (measured 29.10.2026). There, what counts is whether the control itself is enabled.
    static bool Enabled(IUIAutomationElement e)
    {
        var r = Role(e);
        if (r == "TreeItem" || r == "ListItem")
        {
            var h = NativeAncestor(e);
            var c = h != IntPtr.Zero ? Native.Class(h) : "";
            if (c == "SysTreeView32" || c == "SysListView32") return Native.IsWindowEnabled(h);
        }
        return !(Get(e, P_Enabled) is bool en) || en;
    }

    /// Find the target and retry until the deadline while it is missing or disabled (program still building its UI,
    /// e.g. MMC in a slow VM). Each search is bounded on its own.
    static IUIAutomationElement Ready(Win w, JsonNode sel, Deadline dl, int totalMs, bool needEnabled, out string id)
    {
        ToolError last = null;
        int tries = 0;
        bool slow = false;   // last search was cut off by time: give the next one all the remaining time
        bool ownMemo = scopeMemo == null;
        if (ownMemo) scopeMemo = new();
        try
        {
            while (true)
            {
                tries++;
                try
                {
                    long left = totalMs - dl.Ms;
                    var e = Cached(One(w, sel, new Deadline(Decide.AttemptMs(slow, left)), out id));
                    if (!needEnabled || Enabled(e)) return e;
                    last = new ToolError("disabled", "Element is disabled" + (tries > 1 ? " (waited " + dl.Ms + " ms, " + tries + " attempts)" : "") +
                        "; if it becomes enabled later (program still working), act waits up to timeout_ms (max 120000)",
                        new JsonObject { ["target"] = Describe(e, id), ["waited_ms"] = dl.Ms });
                    if (Blocking(w) is JsonArray bw) { last.Extra["blocking_windows"] = bw; throw last; }
                }
                catch (ToolError te) when (te.Code == "not_found" || te.Code == "element_gone")
                {
                    last = te;
                    slow = te.Extra?["truncated"]?.ToString() == "time";
                    if (tries > 1 && te.Extra != null) te.Extra["attempts"] = tries;
                }
                if (dl.Ms + 300 >= totalMs) throw last;
                Thread.Sleep(300);
            }
        }
        finally { if (ownMemo) scopeMemo = null; }
    }

    /// Windows that block w: w itself is disabled and the same process shows another window (message box, dialog).
    /// Real case: a leftover "Information" box made the menu bar unusable, kraft only said "menu_not_opened".
    /// ownedToo: also when w is enabled, report the windows it owns (a modeless box can still swallow the menu).
    static JsonArray Blocking(Win w, bool ownedToo = false)
    {
        bool enabled = Native.IsWindowEnabled(w.H);
        if (enabled && !ownedToo) return null;
        var l = Wins.All().Where(x => x.Pid == w.Pid && x.H != w.H && !x.IsMenu && Native.IsWindowEnabled(x.H) && (!enabled || x.Owner == w.H)).ToList();
        if (l.Count == 0) return null;
        return new JsonArray(l.Take(5).Select(x => (JsonNode)new JsonObject
            { ["hwnd"] = (long)x.H, ["title"] = x.Title, ["class"] = x.Cls, ["owner"] = x.Owner == IntPtr.Zero ? null : (long)x.Owner }).ToArray());
    }

    static readonly HashSet<string> FieldRoles = new() { "Edit", "ComboBox", "Spinner" };

    static string LabelOf(IUIAutomationElement e, Dictionary<string, List<(string, double[])>> cache)
    {
        try
        {
            if (Get(e, P_Rect) is not double[] f || f.Length != 4) return null;
            var parent = walker.GetParentElementBuildCache(e, cr);
            if (parent == null) return null;
            var key = RidKey(parent) ?? "";
            if (!cache.TryGetValue(key, out var sib))
                cache[key] = sib = Walk(parent, 200, 1, 200, 0, new Deadline(600), out _).Skip(1)
                    .Where(n => Role(n.E) == "Text").Select(n => (S(n.E, P_Name), Get(n.E, P_Rect) as double[])).ToList();
            return Decide.LabelFromLayout(f, sib);
        }
        catch { return null; }
    }

    /// Win32 combo box classes that answer CB_GETCOUNT/CB_GETLBTEXT: ComboBox, ComboBoxEx32, WindowsForms10.COMBOBOX…
    static bool IsComboClass(string c) => c.Contains("ComboBox", StringComparison.OrdinalIgnoreCase);

    static ToolError TargetMissing(JsonObject a) =>
        new("bad_args", "target missing" + (new[] { "name", "name_contains", "aid", "role", "class" }.Any(a.ContainsKey)
            ? ": put the selector fields into target, e.g. {\"window\":..., \"target\":{\"role\":\"Edit\"}}" : ""));

    public static JsonObject Find(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        Guard(w);
        var dl = new Deadline(Math.Min(a.Int("timeout_ms", 5000), 20000));
        var sel = a["target"] ?? throw TargetMissing(a);
        int max = a.Int("max", 20);
        bool rects = a.Bool("rects", false);
        var found = Search(w, sel, dl, max, out var trunc);
        var arr = new JsonArray();
        var texts = new Dictionary<string, List<(string, double[])>>();   // texts per parent: walked once for all fields
        foreach (var f in found.Take(max))
        {
            var d = Describe(f.e, NewRef(f.e, (long)w.H));
            if (rects && Get(f.e, P_Rect) is double[] r && r.Length == 4) d["rect"] = new JsonArray((int)r[0], (int)r[1], (int)r[2], (int)r[3]);
            if (FieldRoles.Contains(Role(f.e)) && !dl.Over && LabelOf(f.e, texts) is string lb && Decide.LabelDiffers(lb, S(f.e, P_Name))) d["label"] = lb;
            if (Role(f.e) == "ComboBox" && NativeHwnd(f.e) is var ch && ch != IntPtr.Zero && IsComboClass(Native.Class(ch)))
                d["items_count"] = Native.ComboCount(ch);   // UIA lists at most max_children entries; this is the real number
            arr.Add(d);
        }
        return new JsonObject { ["window"] = w.ToJson(), ["count"] = arr.Count, ["matches"] = arr, ["truncated"] = trunc, ["ms"] = dl.Ms };
    }

    // ------------------------------------------------------------ Verification after actions

    /// Short fingerprint of the window content (bounded) to detect "something changed".
    static string Signature(IntPtr h, int maxEl = 250, int ms = 1200, bool values = true, string excludeRid = null)
    {
        try
        {
            var root = auto.ElementFromHandleBuildCache(h, cr);
            // excludeRid: leave out this element and its subtree (the field that was just written: its own list items,
            // edit part and selection state are not a reaction of the window)
            Func<IUIAutomationElement, bool> skip = excludeRid == null ? null : e => RidKey(e) == excludeRid;
            var nodes = Walk(root, maxEl, 12, 60, 0, new Deadline(ms), out var trunc, noDescend: skip);
            var sb = new StringBuilder(trunc == "time" ? "T\n" : "C\n");
            foreach (var n in nodes)
            {
                if (skip != null && n.Parent >= 0 && skip(n.E)) continue;
                sb.Append(Role(n.E)).Append('|').Append(S(n.E, P_Name)).Append('|').Append(I(n.E, P_Toggle)).Append(I(n.E, P_Expand))
                  .Append(B(n.E, P_Selected) ? 's' : '-').Append(B(n.E, P_Enabled) ? 'e' : 'd');
                if (values && !IsSecret(n.E)) sb.Append('|').Append(S(n.E, P_Value));
                sb.Append('\n');
            }
            return sb.ToString();
        }
        catch { return null; }
    }

    static void WinDiff(List<Win> before, List<Win> after, out List<Win> opened, out List<Win> closed)
    {
        var b = before.Select(x => x.H).ToHashSet();
        var a = after.Select(x => x.H).ToHashSet();
        opened = after.Where(x => !b.Contains(x.H)).ToList();
        closed = before.Where(x => !a.Contains(x.H)).ToList();
    }

    class Verify
    {
        public string Effect;
        public List<Win> Opened = new(), Closed = new();
    }

    /// Waits up to verifyMs for an effect. want(): desired element state reached (or null = not checkable).
    static Verify WaitEffect(Win w, List<Win> before, int verifyMs, Func<bool?> want, string sig0, bool expectMenu = false)
    {
        var dl = new Deadline(verifyMs);
        var v = new Verify();
        long lastSig = -1000;
        while (true)
        {
            Thread.Sleep(80);
            var now = Wins.All();
            WinDiff(before, now, out var opened, out var closed);
            if (opened.Count > 0)
            {
                // also windows of a program that w's process started (menu "Configure ..." runs a separate EXE)
                var pp = Native.ParentPids(opened.Where(x => x.Pid != w.Pid).Select(x => x.Pid));
                opened = opened.Where(x => x.Pid == w.Pid || x.Owner == w.H || (pp.TryGetValue(x.Pid, out var ppid) && ppid == w.Pid)).ToList();
            }
            if (closed.Any(x => x.H == w.H)) { v.Effect = "window_closed"; v.Closed = closed; v.Opened = opened; return v; }
            if (opened.Any(x => expectMenu || !x.IsMenu)) { Thread.Sleep(150); v.Effect = "window_opened"; v.Opened = opened; v.Closed = closed; return v; }
            if (closed.Count > 0 && closed.Any(x => x.Pid == w.Pid && !x.IsMenu)) { v.Effect = "window_closed"; v.Closed = closed; return v; }
            var st = want?.Invoke();
            if (st == true) { v.Effect = "changed"; return v; }
            if (sig0 != null && dl.Ms - lastSig >= 350)
            {
                lastSig = dl.Ms;
                var s1 = Signature(w.H);
                if (Decide.SignatureDiffers(sig0, s1))
                {
                    // The content changes first (button pressed, fields emptied), the dialog closes a moment later:
                    // real case "Save" reported "changed" although the dialog closed. Look again briefly.
                    var g = new Deadline(600);
                    while (!g.Over)
                    {
                        Thread.Sleep(100);
                        WinDiff(before, Wins.All(), out var op2, out var cl2);
                        if (cl2.Any(x => x.H == w.H)) { v.Effect = "window_closed"; v.Closed = cl2; return v; }
                        var pp2 = Native.ParentPids(op2.Where(x => x.Pid != w.Pid).Select(x => x.Pid));
                        var o2 = op2.Where(x => (x.Pid == w.Pid || x.Owner == w.H || (pp2.TryGetValue(x.Pid, out var q2) && q2 == w.Pid)) && (expectMenu || !x.IsMenu)).ToList();
                        if (o2.Count > 0) { v.Effect = "window_opened"; v.Opened = o2; v.Closed = cl2; return v; }
                    }
                    v.Effect = "changed"; return v;
                }
            }
            if (dl.Over) { v.Effect = "unchanged"; return v; }
        }
    }

    static IntPtr NativeHwnd(IUIAutomationElement e)
    {
        try { return e.CurrentNativeWindowHandle; } catch { return IntPtr.Zero; }
    }

    static IntPtr NativeAncestor(IUIAutomationElement e)
    {
        var cur = e;
        for (int i = 0; i < 12 && cur != null; i++)
        {
            var h = NativeHwnd(cur);
            if (h != IntPtr.Zero) return h;
            try { cur = walker.GetParentElement(cur); } catch { return IntPtr.Zero; }
        }
        return IntPtr.Zero;
    }

    static T Pat<T>(IUIAutomationElement e, int id) where T : class
    {
        try { return e.GetCurrentPattern(id) as T; } catch { return null; }
    }

    static int Cur(IUIAutomationElement e, int p) { try { return e.GetCurrentPropertyValue(p) is int i ? i : -1; } catch { return -1; } }
    static bool CurB(IUIAutomationElement e, int p) { try { return e.GetCurrentPropertyValue(p) is bool b && b; } catch { return false; } }
    static string CurS(IUIAutomationElement e, int p) { try { return e.GetCurrentPropertyValue(p) as string ?? ""; } catch { return ""; } }

    // ------------------------------------------------------------ Tool: act

    /// Core act actions (extensions must not override them)
    public static readonly HashSet<string> CoreActions = new()
        { "invoke", "toggle", "set_toggle", "expand", "collapse", "select", "set_value", "type", "nudge", "focus", "scroll_into_view" };

    public static JsonObject Act(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        // UIA to this program is blocked by an earlier call that has not returned (modal dialog): dialog buttons natively
        if (PendingCall(w.Pid) && NativeInvoke(w, a, "pending_call") is JsonObject np) return np;
        try { Guard(w); }
        catch (ToolError te) when (te.Code == "window_cooldown" && NativeInvoke(w, a, te.Code) is JsonObject nc) { return nc; }
        var action = a.Str("action") ?? throw new ToolError("bad_args", "action missing");
        int verifyMs = Math.Min(a.Int("verify_ms", 2500), 15000);
        // waiting for a disabled button (database generation: longer than 10 s, real case 27.11.2026) needs more than 30 s
        int tmoAct = Math.Min(a.Int("timeout_ms", 10000), 120000);
        var dl = new Deadline(tmoAct);
        var t0 = Stopwatch.StartNew();
        IUIAutomationElement e; string id;
        Extensions.Actions.TryGetValue(action, out var ext);
        bool needEnabled = ext?.NeedsEnabled ?? action != "read";
        bool ownMemo = scopeMemo == null;   // the within scope is searched once for the list box path and Ready
        if (ownMemo) scopeMemo = new();
        try
        {
        if (action == "select" && ListBoxSelect(w, a["target"], dl, t0) is JsonObject lbr) return lbr;
        try { e = Ready(w, a["target"] ?? throw TargetMissing(a), dl, tmoAct, needEnabled, out id); }
        catch (ToolError te) when (te.Code == "uia_timeout" && NativeInvoke(w, a, te.Code) is JsonObject nt) { return nt; }
        catch (ToolError te) when (te.Code == "not_found" && action == "select")
        {
            if (NativeRow(w, a["target"]) is not { } nr) throw;
            // Row only visible natively (UIA proxy exposes no items): select like the keyboard, as for UIA rows
            var m = ListViewSelectRow(nr.lv, nr.idx, out var isSel) ?? "none worked";
            bool ok = isSel?.Invoke() == true;
            // LVM_SETITEMSTATE alone: the list shows the selection, but the program was not told (no LVN_ITEMCHANGED from a key)
            bool silent = m.StartsWith("LVM_SETITEMSTATE");
            var r = new JsonObject
            {
                ["action"] = action, ["method"] = m + " (native row)", ["effect"] = ok ? (m == "none" ? "already" : "changed") : "unchanged",
                ["verified"] = ok && !silent, ["target"] = new JsonObject { ["role"] = "ListItem", ["name"] = nr.name, ["native_row"] = nr.idx },
                ["list"] = ListState(nr.lv), ["ms"] = t0.ElapsedMilliseconds,
            };
            if (ok && silent) r["note"] = "selected in the list only; the program may not have noticed (check before acting on the selection)";
            return r;
        }
        }
        finally { if (ownMemo) scopeMemo = null; }
        long searchMs = t0.ElapsedMilliseconds;
        var role = Role(e);
        var before = Wins.All();
        var kids0 = Native.ChildProcesses(w.Pid).Select(x => x.pid).ToHashSet();
        string method = null;
        Func<bool?> want = null;
        string sig0 = null;
        bool unverifiable = false;
        string sigNV0 = null, value0 = null;   // set_value/type: window without values, value before
        string excl = null;                     // set_value/type: RuntimeId of the field (left out of the reaction check)
        bool win32Input = false;                // set_value/type went into a Win32 edit field (dialogs react to it)
        var fg0 = Native.GetForegroundWindow();
        var res = new JsonObject();

        switch (action)
        {
            case "invoke":
                sig0 = Signature(w.H);
                lastFire = null;
                method = DoInvoke(e, a.Str("method"));
                // A slow provider returns within a moment; a modal dialog keeps the call inside the program
                if (lastFire?.T.IsAlive == true && !lastFire.T.Join(1500))
                {
                    // The program is still inside the call (its click handler shows a modal dialog): UIA to it is
                    // blocked, so verify only by windows opening/closing, and act on its dialogs natively.
                    lock (pendingCalls) pendingCalls[w.Pid] = (lastFire, Array.Empty<IntPtr>());
                    sig0 = null;
                    res["pending_call"] = true;
                    res["pending_hint"] = "The program has not returned from the click yet (modal dialog?). UIA to it is blocked until " +
                        "that dialog is closed: act invoke on the dialog's buttons by name works without UIA; read with native:true";
                }
                break;
            case "toggle":
            case "set_toggle":
            {
                if (!B(e, P_HasToggle)) throw new ToolError("no_pattern", role + " has no Toggle pattern");
                var tp = Pat<IUIAutomationTogglePattern>(e, PT_Toggle);
                int st0 = (int)tp.CurrentToggleState;
                int target = action == "toggle" ? (st0 == 1 ? 0 : 1) : (a["state"] is JsonValue sb0 && sb0.TryGetValue<bool>(out var bst) ? (bst ? "on" : "off") : a.Str("state") ?? a.Str("value")) switch
                    { "on" or "an" or "true" => 1, "off" or "aus" or "false" => 0, _ => throw new ToolError("bad_args", "state: on|off") };
                if (st0 == target) { res["unchanged_reason"] = "was already " + (target == 1 ? "on" : "off"); method = "none"; want = () => true; break; }
                if (BmClick(e, () => (int)tp.CurrentToggleState == target) is bool) method = "BM_CLICK";
                else
                {
                    // One Toggle at a time, then wait for the state to move: Chromium applies it asynchronously, and the
                    // old loop toggled again while the state still read the old value (web checkbox stayed off).
                    // Three steps at most for tri-state boxes (off -> on -> mixed -> off).
                    Fire(() =>
                    {
                        for (int i = 0; i < 3 && (int)tp.CurrentToggleState != target; i++)
                        {
                            int s0 = (int)tp.CurrentToggleState;
                            tp.Toggle();
                            var td = new Deadline(1500);
                            while ((int)tp.CurrentToggleState == s0 && !td.Over) Thread.Sleep(50);
                            if ((int)tp.CurrentToggleState == s0) break;
                        }
                    }, 6000);
                    method = "Toggle";
                }
                want = () => (int)tp.CurrentToggleState == target;
                break;
            }
            case "expand":
            case "collapse":
            {
                var ep = Pat<IUIAutomationExpandCollapsePattern>(e, PT_Expand) ?? throw new ToolError("no_pattern", role + " has no ExpandCollapse pattern");
                int target = action == "expand" ? 1 : 0;
                if ((int)ep.CurrentExpandCollapseState == target || (int)ep.CurrentExpandCollapseState == 3)
                { method = "none"; want = () => true; res["unchanged_reason"] = "state was already " + action; break; }
                var (tree, item) = TreeItemHandle(e);
                if (item != IntPtr.Zero)
                {
                    // like the keyboard: select the item, then Right/Left arrow to the tree (MMC receives TVN_ITEMEXPANDING)
                    Native.Send(tree, Native.TVM_SELECTITEM, 9, (long)item, 3000);
                    Native.PostMessage(tree, 0x0100 /* WM_KEYDOWN */, (IntPtr)(target == 1 ? 0x27 : 0x25), IntPtr.Zero);
                    Native.PostMessage(tree, 0x0101 /* WM_KEYUP */, (IntPtr)(target == 1 ? 0x27 : 0x25), (IntPtr)unchecked((int)0xC0000001));
                    method = "TVM_SELECTITEM + " + (target == 1 ? "VK_RIGHT" : "VK_LEFT");
                }
                else
                {
                    Fire(() => { if (target == 1) ep.Expand(); else ep.Collapse(); });
                    method = "ExpandCollapse." + (target == 1 ? "Expand" : "Collapse");
                }
                want = () => { int s = (int)ep.CurrentExpandCollapseState; return s == target || (target == 1 && s == 2); };
                break;
            }
            case "select":
                method = DoSelect(e, role, out want);
                break;
            case "set_value":
            {
                var text = a.Str("text") ?? throw new ToolError("bad_args", "text missing");
                bool secret = a.Bool("secret", false) || B(e, P_Pw);
                if (secret && RidKey(e) is string sk) lock (secretFields) secretFields.Add(sk);
                var vp = Pat<IUIAutomationValuePattern>(e, PT_Value);
                var eh = Win32Edit(e);
                excl = RidKey(e);
                sigNV0 = Signature(w.H, values: false, excludeRid: excl);
                var cbh = NativeHwnd(e);
                var cbc = cbh != IntPtr.Zero ? Native.Class(cbh) : "";
                if (cbc == "SysDateTimePick32")
                {
                    // Date/time picker: no Value pattern; the program learns the value from DTN_DATETIMECHANGE (real case
                    // 27.11.2026: 25 minutes lost with keys and pixel clicks on the calendar).
                    var cur = Native.DtpGet(cbh);
                    var now = DateTime.Now;
                    var dt = Decide.DateTimeValue(text, cur ?? new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second))
                        ?? throw new ToolError("bad_args", "text is not a date/time: yyyy-MM-dd or dd.MM.yyyy, optionally with HH:mm[:ss], or only HH:mm[:ss]");
                    win32Input = true;
                    want = () => Native.DtpGet(cbh) is DateTime g && g == dt;
                    res["date_value"] = dt.ToString("yyyy-MM-dd HH:mm:ss");
                    if (cur == dt) { method = "none"; res["unchanged_reason"] = "value was already set"; break; }
                    if (!Native.DtpSet(cbh, dt, out method, out bool notified))
                        throw new ToolError("not_set", "The date/time picker did not take the value (outside its allowed range?)",
                            new JsonObject { ["value_now"] = cur?.ToString("yyyy-MM-dd HH:mm:ss") });
                    if (!notified)
                    {
                        // the field shows the value, but the program was told another one (or nothing): never a success
                        unverifiable = true;
                        res["notified"] = false;
                        res["hint"] = "The field shows the value, but the program was not told exactly this value (the arrow keys " +
                                      "ended elsewhere, e.g. day 29 to 31 or a range limit). Set another date first and then this one, " +
                                      "or check the result in the program";
                    }
                    break;
                }
                if (cbc == "ComboBox" && !Native.IsDropDownList(cbh) && Native.ComboCount(cbh) > 0)
                {
                    // Combo box with an edit field: text equal to an entry chooses the entry (CBN_SELCHANGE, like the
                    // keyboard); before 0.6.2 only the text was written and the program kept the old entry.
                    int n = Native.ComboCount(cbh);
                    var items = Enumerable.Range(0, Math.Min(n, 2000)).Select(i => Native.ComboItem(cbh, i)).ToList();
                    int hit = Decide.ComboIndex(items, text);
                    if (hit != -1)
                    {
                        if (!secret) value0 = Native.GetText(cbh);
                        if (Native.Send(cbh, Native.CB_GETDROPPEDSTATE, 0, 0, 1000) != IntPtr.Zero) Native.Send(cbh, Native.CB_SHOWDROPDOWN, 0, 0, 2000);
                        method = ComboChoose(cbh, text, out var ci2);
                        win32Input = true;
                        res["in_list"] = true;
                        want = () => Native.ComboCurSel(cbh) == ci2;
                        break;
                    }
                    res["in_list"] = false;
                    res["items_count"] = n;
                }
                if (cbh != IntPtr.Zero && cbc == "ComboBox" && Native.IsDropDownList(cbh))
                {
                    // Win32 selection list (no edit part): choose the entry, the program gets CBN_SELCHANGE.
                    // Value.SetValue only changed the display there (real case 25.11.2026).
                    int cur = Native.ComboCurSel(cbh);
                    value0 = cur >= 0 ? Native.ComboItem(cbh, cur) : "";
                    if (Native.ComboCount(cbh) > 0 && Native.Send(cbh, Native.CB_GETDROPPEDSTATE, 0, 0, 1000) != IntPtr.Zero)
                        Native.Send(cbh, Native.CB_SHOWDROPDOWN, 0, 0, 2000);
                    method = ComboChoose(cbh, text, out var ci);
                    win32Input = true;
                    want = () => Native.ComboCurSel(cbh) == ci;
                }
                else if (eh != IntPtr.Zero)
                {
                    // Win32 edit field (also the edit part of a combo box): like a keystroke, so that the dialog notices the input
                    if (!secret) value0 = Native.GetText(eh);
                    win32Input = true;
                    method = a.Bool("notify", true) ? SetTextNotify(eh, text) : SetText(eh, text);
                    if (!secret && Native.GetText(eh) != text) { SetText(eh, text); method += " + WM_SETTEXT (autocomplete corrected)"; }
                    if (!secret) want = () => Native.GetText(eh) == text;
                }
                else if (vp != null && vp.CurrentIsReadOnly == 0)
                {
                    if (!secret) value0 = vp.CurrentValue;
                    Fire(() => vp.SetValue(text), 1000);
                    method = "Value.SetValue";
                    if (!secret) want = () => vp.CurrentValue == text;
                }
                else
                {
                    var h = NativeHwnd(e);
                    var hc = h == IntPtr.Zero ? "" : Native.Class(h);
                    if (h == IntPtr.Zero || !(hc == "Edit" || hc.StartsWith("RichEdit") || hc.StartsWith("RICHEDIT")))
                        throw new ToolError("no_pattern", role + " has no writable Value pattern and is not a Win32 edit field");
                    if (!secret) value0 = Native.GetText(h);
                    method = SetText(h, text);
                    if (!secret) want = () => Native.GetText(h) == text;
                }
                if (secret) { unverifiable = true; res["value_check"] = "not read (password field/secret)"; }
                break;
            }
            case "type":
            {
                // Keyboard input into ONE element in the background: no foreground, no cursor, no global keyboard input.
                var text = a.Str("text") ?? throw new ToolError("bad_args", "text missing");
                bool secret = a.Bool("secret", false) || B(e, P_Pw);
                if (secret && RidKey(e) is string sk) lock (secretFields) secretFields.Add(sk);
                var chars = TextInput.Chars(text);
                var eh = Win32Edit(e, singleLineOnly: false);
                if (eh == IntPtr.Zero && NativeHwnd(e) is var rh && rh != IntPtr.Zero && Native.Class(rh).StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)) eh = rh;
                if (eh == IntPtr.Zero)
                    // Web content (Chromium) is not possible in the background: any focus change (UIA SetFocus, LegacyIAccessible)
                    // activates the browser window, and WM_CHAR without it is lost while the window is inactive
                    // (measured with Edge on Windows 11). Value.SetValue works in the background.
                    throw new ToolError("no_pattern", "type works only for Win32 edit fields; for web content and other fields use set_value " +
                        "(background, Value pattern)");
                excl = RidKey(e);
                sigNV0 = Signature(w.H, values: false, excludeRid: excl);
                win32Input = true;
                Func<string> read = () => Native.GetText(eh);
                if (!secret) value0 = read();
                // clear: select everything, the typed text replaces it; otherwise caret to the end
                Native.Send(eh, EM_SETSEL, a.Bool("clear", false) ? 0 : int.MaxValue, a.Bool("clear", false) ? -1 : int.MaxValue);
                foreach (var c in chars) Native.Send(eh, WM_CHAR, c, 1, 2000);
                method = secret ? "WM_CHAR" : "WM_CHAR x" + chars.Count;   // no length of a secret
                if (secret) { unverifiable = true; res["value_check"] = "not read (password field/secret)"; }
                else
                {
                    var expect = a.Bool("clear", false) ? text.Replace("\r\n", "\n") : null;
                    want = () => { var v = (read() ?? "").Replace("\r\n", "\n"); return expect != null ? v == expect : v != value0 && v.Contains(text.Replace("\r\n", "\n")); };
                }
                break;
            }
            case "nudge":
                // WPF re-evaluates CanExecute (e.g. "Next") only on user input (CommandManager.RequerySuggested).
                // Harmless input event to the window, without moving mouse or focus.
                Nudge(w.H);
                method = "WM_KEYUP(F24) + WM_MOUSEMOVE";
                want = () => true;
                break;
            case "focus":
                e.SetFocus();
                method = "SetFocus";
                want = () => CurB(e, P_Focus);
                break;
            case "scroll_into_view":
                (Pat<IUIAutomationScrollItemPattern>(e, PT_ScrollItem) ?? throw new ToolError("no_pattern", "no ScrollItem pattern")).ScrollIntoView();
                method = "ScrollItem.ScrollIntoView";
                want = () => true;
                break;
            default:
            {
                // Extension point: act actions from agent/ext (IActAction)
                if (ext == null)
                    throw new ToolError("bad_args", "unknown action: " + string.Join("|", CoreActions.Concat(Extensions.Actions.Keys)));
                var c = new ActContext { Window = w, Element = e, Role = role, Args = a, Result = res };
                method = ext.Run(c);
                want = c.Want;
                unverifiable = c.Unverifiable;
                break;
            }
        }

        long actMs = t0.ElapsedMilliseconds;
        var v = method == "none" ? new Verify { Effect = "already" }
              : unverifiable ? new Verify { Effect = "unverifiable" } : WaitEffect(w, before, verifyMs, want, sig0);
        bool pend = res["pending_call"] != null;
        if (pend && v.Opened.Count > 0)
            lock (pendingCalls) if (pendingCalls.TryGetValue(w.Pid, out var pc)) pendingCalls[w.Pid] = (pc.call, v.Opened.Select(x => x.H).ToArray());
        if (v.Effect == "unchanged" && action == "invoke" && a.Str("fallback") == "auto" && !pend)
        {
            // Second path only on request: an undetected effect must not be triggered twice.
            var m2 = DoInvoke(Cached(e), method == "Invoke" ? "bm_click" : "legacy", fallbackOnly: true);
            if (m2 != null)
            {
                method += " -> " + m2;
                v = WaitEffect(w, before, verifyMs, null, sig0);
            }
        }
        if (v.Effect == "unchanged" && (action == "invoke" || ext != null))
        {
            // The button started another program whose window takes seconds (real case: "Monitor" in a setup program,
            // window after 5 to 10 s). Wait for it instead of reporting "unchanged".
            var kids = Native.ChildProcesses(w.Pid).Where(x => !kids0.Contains(x.pid)).ToList();
            if (kids.Count > 0)
            {
                var kp = kids.Select(x => x.pid).ToHashSet();
                var kdl = new Deadline(Math.Min(a.Int("late_window_ms", 12000), 30000));
                List<Win> kw = new();
                while (!kdl.Over && (kw = Wins.All().Where(x => kp.Contains(x.Pid)).ToList()).Count == 0) Thread.Sleep(200);
                v = kw.Count > 0 ? new Verify { Effect = "window_opened", Opened = kw } : new Verify { Effect = "process_started" };
                res["started"] = new JsonArray(kids.Select(x => (JsonNode)x.exe).ToArray());
            }
        }
        HiddenOpened(before, res);
        if (action == "set_value" && v.Effect == "unchanged" && method == "Value.SetValue" && sigNV0 != null
            && Decide.SignatureDiffers(sigNV0, Signature(w.H, values: false, excludeRid: excl)))
        {
            // The field does not read the value back, but the window changed outside it (File Explorer's Name cell: the
            // row is rebuilt under the new name and the old element keeps the old value; kraft reported "unchanged"
            // although the file was renamed). Report the reaction, not a failure; the caller checks with read.
            v.Effect = "changed";
            res["value_check"] = "the field does not read back the new value, but the window changed: check with read";
        }
        if ((action == "set_value" || action == "type") && (v.Effect == "changed" || v.Effect == "unverifiable"))
        {
            // Did the window react to the input (a button enabled, text shown, ...)? Values themselves do not count.
            bool reacted = false;
            var rd = new Deadline(800);
            while (sigNV0 != null)
            {
                var s1 = Signature(w.H, values: false, excludeRid: excl);
                if (Decide.SignatureDiffers(sigNV0, s1)) { reacted = true; break; }
                if (rd.Over) break;
                Thread.Sleep(120);
            }
            res["reacted"] = reacted;
            v.Effect = Decide.InputEffect(v.Effect, reacted, win32Input, value0 != null && value0 == a.Str("text"));
            if (v.Effect == "already") res["unchanged_reason"] = "value was already set, window did not react";
            else if (!reacted && win32Input)
            {
                // Win32 dialog: the text is in the field, but nothing outside the field changed (e.g. "Finish" stays
                // disabled): effect value_set.
                if (v.Effect == "value_set") res["value_set"] = true;
                res["hint"] = method != null && method.StartsWith("CB_SETCURSEL")
                    ? "Entry chosen and the program notified (CBN_SELCHANGE), but nothing else in the window changed. Fine if nothing depends on it; otherwise check with read"
                    : "Text is in the field, but the dialog did not react (no button enabled, no text changed). " +
                      "Fine if nothing depends on it; otherwise check with read" + (action == "set_value" ? ", try action type" : "");
            }
            else if (!reacted)
                res["hint"] = "Value set; nothing else in the window changed";
        }
        // Background check: kraft never activates windows on purpose; some providers do it themselves (Chromium on SetFocus)
        if (Native.GetForegroundWindow() is var fg1 && fg1 != fg0 && fg1 != IntPtr.Zero)
            res["foreground_changed"] = Wins.All().FirstOrDefault(x => x.H == fg1) is Win fw && Config.Allowed(fw.Proc) ? (JsonNode)fw.Title : (JsonNode)true;
        long verifyDone = t0.ElapsedMilliseconds;
        res["action"] = action;
        res["method"] = method;
        res["effect"] = v.Effect;
        res["verified"] = v.Effect != "unchanged" && v.Effect != "unverifiable";
        // List rows: what is selected in the list now (check this before an action on "the current selection")
        if (action == "select" && role == "ListItem" && ListItemHandle(e) is var (slv, _) && slv != IntPtr.Zero)
            try { res["list"] = ListState(slv); } catch { }
        res["target"] = Describe(e, id);
        if (LastOneUnconfirmed) res["target"]["unique"] = "not confirmed (search truncated by time; another match may exist)";
        if (!pend) try
        {
            var st = States(Cached(e));
            if (!st.ContainsKey("value") && res["target"] is JsonObject t0v) t0v.Remove("value");   // value now empty
            foreach (var kv in st) res["target"][kv.Key] = kv.Value;
        }
        catch { }
        if (IsSecret(e) && res["target"] is JsonObject tobj && tobj.ContainsKey("value")) tobj["value"] = "***";
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened, 8);
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => Config.Allowed(x.Proc)).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
        if (v.Effect == "unchanged" && res["hint"] == null)
            res["hint"] = action == "invoke"
                ? "No effect detected. Do not blindly repeat: check with read; if needed, act with fallback:\"auto\" (BM_CLICK/DoDefaultAction)"
                : "State not as expected: check with read";
        res["ms"] = t0.ElapsedMilliseconds;
        res["t"] = new JsonObject { ["search"] = searchMs, ["action"] = actMs - searchMs, ["verify"] = verifyDone - actMs, ["rest"] = t0.ElapsedMilliseconds - verifyDone };
        return res;
    }

    /// Windows of processes outside the allowlist that appeared during the action (print/save dialogs of a helper
    /// program, an editor started by "Show log"): kraft cannot see or operate them, but must say that they are there.
    /// Real case 27.11.2026: a hidden "Save Print Output As" dialog, five print jobs hung for two hours and test cases
    /// were rated as failed. Only process names and counts, never titles.
    static void HiddenOpened(List<Win> before, JsonObject res)
    {
        try
        {
            var b = before.Select(x => x.H).ToHashSet();
            var hid = Wins.All().Where(x => !b.Contains(x.H) && !x.IsMenu && !Config.Allowed(x.Proc)).ToList();
            if (hid.Count == 0) return;
            res["hidden_opened"] = new JsonArray(hid.GroupBy(x => x.Proc, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key)
                .Select(g => (JsonNode)new JsonObject { ["process"] = g.Key, ["windows"] = g.Count() }).ToArray());
            res["hidden_hint"] = "New windows of processes outside the allowlist opened (e.g. a save or print dialog); kraft cannot see them. " +
                                 "They may wait for input: " + Wins.AllowHint((JsonArray)res["hidden_opened"].DeepClone());
        }
        catch { }
    }

    /// select on a row of a Win32 list box (ListBox) in a within scope: find the text natively (complete, also with
    /// thousands of rows) and choose it with LB_SETCURSEL + LBN_SELCHANGE. Real case 26.11.2026: a row in a list with
    /// 1990 entries was "not found" because the UIA search ran out of time. Null: not applicable (normal path).
    static JsonObject ListBoxSelect(Win w, JsonNode target, Deadline dl, Stopwatch t0)
    {
        if (target is not JsonObject s || s["within"] == null || s.Str("name") is not string nm) return null;
        if (s.Str("aid") != null || s.Str("class") != null || s["index"] != null) return null;
        if (s.Str("role") is string role && !string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase)) return null;
        IUIAutomationElement scope;
        try { scope = Scope(w, s["within"], dl); } catch (ToolError) { return null; }
        var lb = NativeHwnd(scope);
        if (lb == IntPtr.Zero || Native.Class(lb) != "ListBox" || Native.ListBoxMulti(lb) || Native.ListBoxNoStrings(lb)) return null;
        // disabled list or a modal box open: the normal path reports disabled/blocked
        if (!Native.IsWindowEnabled(lb) || !Native.IsWindowEnabled(w.H)) return null;
        int n = Native.ListBoxCount(lb);
        if (n <= 0 || n > 20000) return null;
        var items = Enumerable.Range(0, n).Select(i => Native.ListBoxItem(lb, i)).ToList();
        if (items.All(x => x == null)) return null;   // owner-drawn without texts: UIA path
        int idx = Decide.ComboIndex(items, nm);
        if (idx == -2)
            throw new ToolError("ambiguous_target", "Several rows match \"" + nm + "\" except for case or spaces: give the exact text",
                new JsonObject { ["candidates"] = new JsonArray(items.Where(x => x != null && Decide.Norm(x) == Decide.Norm(nm)).Select(x => (JsonNode)x).ToArray()) });
        int cur0 = (int)(long)Native.Send(lb, Native.LB_GETCURSEL, 0, 0, 1000);
        if (idx < 0)
            throw new ToolError("not_found", "No row \"" + nm + "\" in the list box (" + n + " rows, searched completely)",
                new JsonObject { ["within"] = Describe(scope), ["list"] = new JsonObject { ["rows"] = n, ["selected"] = cur0 >= 0 ? new JsonArray((JsonNode)items[cur0]) : new JsonArray() } });
        var before = Wins.All();
        string method;
        bool ok;
        if (cur0 == idx) { method = "none"; ok = true; }
        else { ok = Native.ListBoxChoose(lb, idx); method = "LB_SETCURSEL(" + idx + ") + LBN_SELCHANGE"; }
        var v = method == "none" ? new Verify { Effect = "already" } : WaitEffect(w, before, 1500, () => ok ? true : null, null);
        var res = new JsonObject
        {
            ["action"] = "select", ["method"] = method, ["effect"] = ok ? v.Effect : "unchanged", ["verified"] = ok,
            ["target"] = new JsonObject { ["role"] = "ListItem", ["name"] = items[idx], ["native_row"] = idx },
            ["list"] = new JsonObject { ["rows"] = n, ["selected"] = new JsonArray((JsonNode)items[idx]) },
            ["ms"] = t0.ElapsedMilliseconds,
        };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened, 8);
        return res;
    }

    /// Pattern call of Fire: its thread, and whether the client gave up (UIA transaction timeout) while the program was
    /// still inside the call.
    sealed class FireCall { public Thread T; public volatile bool TimedOut; }

    /// Pattern call of the last Fire in this thread (still running = the provider has not returned).
    [ThreadStatic] static FireCall lastFire;

    /// Pattern calls that did not return, per process: an Invoke whose handler shows a modal dialog stays inside the
    /// program until the dialog is closed, and UIA to that process times out meanwhile (all its windows). The client
    /// gives up after the UIA transaction timeout (3 s) while the program is still inside the call, so the state is
    /// tied to the windows the click opened: blocked while one of them is open (or the call is still running).
    static readonly Dictionary<int, (FireCall call, IntPtr[] opened)> pendingCalls = new();

    static bool PendingCall(int pid)
    {
        lock (pendingCalls)
        {
            if (!pendingCalls.TryGetValue(pid, out var p)) return false;
            // a call that returned normally (non-modal window opened slowly) releases the program at once
            if (p.call.T.IsAlive || (p.call.TimedOut && p.opened.Any(h => Native.IsWindow(h) && Native.IsWindowVisible(h)))) return true;
            pendingCalls.Remove(pid);
            return false;
        }
    }

    /// act invoke on a push button of a dialog without any UIA call: the button is found among the Win32 child windows
    /// (name as read with native:true, or aid = control ID) and clicked with WM_COMMAND(BN_CLICKED) to its parent.
    /// Used when UIA to the window is blocked (pending call, uia_timeout, cooldown); null = not applicable.
    static JsonObject NativeInvoke(Win w, JsonObject a, string reason)
    {
        if (a.Str("action") != "invoke" || a["target"] is not JsonObject t) return null;
        if (t.Any(kv => kv.Key is not ("name" or "name_contains" or "aid" or "role"))) return null;
        if (t.Str("role") is string r && !r.Equals("Button", StringComparison.OrdinalIgnoreCase)) return null;
        string name = t.Str("name"), nc = t.Str("name_contains"), aid = t.Str("aid");
        var hits = Native.Descendants(w.H).Where(h => Native.IsWindowVisible(h)
            && Decide.CommandButton(Native.Class(h), (long)Native.GetWindowLongPtr(h, -16), null)
            && Decide.NativeButtonMatch(Native.GetText(h, 300) ?? "", Native.GetDlgCtrlID(h), name, nc, aid)).ToList();
        if (hits.Count != 1) return null;
        var b = hits[0];
        var tgt = new JsonObject { ["role"] = "Button", ["name"] = Decide.MenuText(Native.GetText(b, 300) ?? ""), ["aid"] = Native.GetDlgCtrlID(b).ToString(), ["class"] = Native.Class(b) };
        if (!Native.IsWindowEnabled(b)) throw new ToolError("disabled", "Element is disabled (Win32 button, read without UIA)", new JsonObject { ["target"] = tgt });
        if (!ChainEnabled(b))
            throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first",
                new JsonObject { ["target"] = tgt, ["blocking_windows"] = Blocking(w) });
        var t0 = Stopwatch.StartNew();
        var before = Wins.All();
        Native.PostMessage(Native.GetParent(b), Native.WM_COMMAND, (IntPtr)(Native.GetDlgCtrlID(b) & 0xFFFF), b);
        var v = WaitEffect(w, before, Math.Min(a.Int("verify_ms", 2500), 15000), null, null);
        var res = new JsonObject
        {
            ["action"] = "invoke", ["method"] = "WM_COMMAND(BN_CLICKED)", ["native"] = true, ["native_reason"] = reason,
            ["effect"] = v.Effect, ["verified"] = v.Effect != "unchanged", ["target"] = tgt,
        };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened, 8);
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => Config.Allowed(x.Proc)).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
        if (v.Effect == "unchanged") res["hint"] = "Button clicked without UIA, but no window opened or closed; check with read native:true or screenshot. Do not blindly repeat";
        res["ms"] = t0.ElapsedMilliseconds;
        return res;
    }

    /// The button and all windows above it are enabled. A modal dialog disables its owner, not the owner's buttons: a
    /// posted click would still reach them (the dialog's message loop dispatches it) and run the handler a second time.
    /// Only up to the top-level window: GetParent of a dialog returns its owner, which the dialog itself disables.
    static bool ChainEnabled(IntPtr h)
    {
        var root = Native.GetAncestor(h, 2 /* GA_ROOT */);
        for (int i = 0; h != IntPtr.Zero && i < 50; i++)
        {
            if (!Native.IsWindowEnabled(h)) return false;
            if (h == root) break;
            h = Native.GetAncestor(h, 1 /* GA_PARENT */);
        }
        return true;
    }

    /// Fire a pattern call, wait at most waitMs for it, then verify. Some providers return late
    /// (Win32 TreeView expand: 2 s, Invoke with a modal dialog: until the dialog is closed); the effect is often
    /// there immediately. Errors within waitMs are propagated, later ones are only logged.
    static void Fire(Action call, int waitMs = 300)
    {
        lastFire = null;
        Exception err = null;
        var fc = new FireCall();
        var t = new Thread(() =>
        {
            try { call(); }
            catch (Exception e)
            {
                err = e;
                if (e is COMException ce && (uint)ce.HResult == 0x80131505) fc.TimedOut = true;
                Log.Write("Pattern call (late) " + e.GetType().Name + ": " + e.Message);
            }
        }) { IsBackground = true };
        fc.T = t;
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        lastFire = fc;
        if (t.Join(waitMs) && err != null)
            throw err is COMException ce ? Com(ce, "Pattern call") : err;
    }

    public static void Nudge(IntPtr top)
    {
        Native.PostMessage(top, 0x0101 /* WM_KEYUP */, (IntPtr)0x87 /* VK_F24 */, (IntPtr)unchecked((int)0xC0000001));
        Native.PostMessage(top, 0x0200 /* WM_MOUSEMOVE */, IntPtr.Zero, IntPtr.Zero);
    }

    const uint WM_CHAR = 0x0102, EM_SETSEL = 0x00B1;

    /// Win32 edit control of an element: the element itself (class Edit) or the edit part of an editable combo box
    /// (ComboBox, ComboBoxEx32). Drop-down list combo boxes have no edit part.
    static IntPtr Win32Edit(IUIAutomationElement e, bool singleLineOnly = true)
    {
        var h = NativeHwnd(e);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var c = Native.Class(h);
        if (c == "ComboBox" || c == "ComboBoxEx32") h = Native.ChildrenOfClass(h, "Edit").FirstOrDefault();
        else if (c != "Edit") return IntPtr.Zero;
        if (h == IntPtr.Zero) return IntPtr.Zero;
        bool multi = ((long)Native.GetWindowLongPtr(h, -16) & 0x4 /* ES_MULTILINE */) != 0;
        return singleLineOnly && multi ? IntPtr.Zero : h;
    }

    static string SetText(IntPtr h, string text)
    {
        Native.SendMessageTimeoutText(h, Native.WM_SETTEXT, IntPtr.Zero, text, Native.SMTO_ABORTIFHUNG, 3000, out _);
        return "WM_SETTEXT";
    }

    /// Set text so that the dialog notices it. WM_SETTEXT alone is not user input for every dialog: in "Map Network Drive"
    /// "Finish" stayed disabled, also with CBN_EDITCHANGE sent explicitly (measured on Windows 11). Typing every
    /// character as WM_CHAR is scrambled by autocomplete ("\\127.0.0.1\a" became "\127.0.0.1\a\"). Therefore: all but the last
    /// character via WM_SETTEXT, caret to the end, the last character as WM_CHAR (the edit control then reports the change
    /// like a keystroke). Empty text: one character, select all, backspace.
    static string SetTextNotify(IntPtr h, string text)
    {
        var (head, tail) = TextInput.SplitLast(text);
        if (text == "")
        {
            SetText(h, " ");
            Native.Send(h, EM_SETSEL, 0, -1);
            Native.Send(h, WM_CHAR, 0x08, 1);
            return "WM_SETTEXT + WM_CHAR(backspace)";
        }
        if (tail == null) return SetText(h, text);
        SetText(h, head);
        Native.Send(h, EM_SETSEL, head.Length, head.Length);
        foreach (var c in tail) Native.Send(h, WM_CHAR, c, 1);
        return "WM_SETTEXT + WM_CHAR";
    }

    static string DoInvoke(IUIAutomationElement e, string method, bool fallbackOnly = false)
    {
        var h = NativeHwnd(e);
        string cls = h != IntPtr.Zero ? Native.Class(h) : "";
        if (method == "bm_click" && cls == "Button") { Native.PostMessage(h, Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero); return "BM_CLICK"; }
        if (method == "legacy" || (method == "bm_click" && cls != "Button"))
        {
            var lp = Pat<IUIAutomationLegacyIAccessiblePattern>(e, PT_Legacy);
            if (lp != null) { Fire(() => lp.DoDefaultAction()); return "Legacy.DoDefaultAction"; }
            if (fallbackOnly) return null;
        }
        if (fallbackOnly) return null;
        var ip = Pat<IUIAutomationInvokePattern>(e, PT_Invoke);
        if (ip != null)
        {
            if (method != "invoke" && h != IntPtr.Zero && Decide.CommandButton(cls, (long)Native.GetWindowLongPtr(h, -16), Role(e)))
            {
                if (!ChainEnabled(h))
                    throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first");
                // Win32 or WinForms button: exactly the message the dialog receives on a click (BN_CLICKED to the
                // parent window). Works without activation and returns immediately, even if a modal dialog follows
                // (UIA Invoke on a WinForms button blocks the program's UIA until such a dialog is closed).
                var parent = Native.GetParent(h);
                int ctl = Native.GetDlgCtrlID(h);
                Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)(ctl & 0xFFFF), h);
                return "WM_COMMAND(BN_CLICKED)";
            }
            Fire(() => ip.Invoke());
            return "Invoke";
        }
        if (B(e, P_HasSelItem)) { var sp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem); Fire(() => sp.Select()); return "SelectionItem.Select"; }
        if (B(e, P_HasToggle)) { var tp = Pat<IUIAutomationTogglePattern>(e, PT_Toggle); Fire(() => tp.Toggle()); return "Toggle"; }
        if (B(e, P_HasExpand)) { var xp = Pat<IUIAutomationExpandCollapsePattern>(e, PT_Expand); Fire(() => xp.Expand()); return "ExpandCollapse.Expand"; }
        var lp2 = Pat<IUIAutomationLegacyIAccessiblePattern>(e, PT_Legacy);
        if (lp2 != null) { Fire(() => lp2.DoDefaultAction()); return "Legacy.DoDefaultAction"; }
        throw new ToolError("no_pattern", Role(e) + " has no Invoke/SelectionItem/Toggle/Legacy pattern");
    }

    /// Win32 tree (SysTreeView32): HTREEITEM from the UIA proxy's RuntimeId. The UIA proxy takes about 2 s for Expand/Select
    /// (measured in MMC, 28.10.2026); the messages take effect immediately and notify MMC like a user would.
    static (IntPtr tree, IntPtr item) TreeItemHandle(IUIAutomationElement e)
    {
        if (Role(e) != "TreeItem") return (IntPtr.Zero, IntPtr.Zero);
        var tree = NativeAncestor(e);
        if (tree == IntPtr.Zero || Native.Class(tree) != "SysTreeView32") return (IntPtr.Zero, IntPtr.Zero);
        // RuntimeId of the UIA TreeView proxy: [0x2A, hwnd, 4, HTREEITEM low, HTREEITEM high] (measured 28.10.2026)
        int[] rid;
        try { rid = (int[])e.GetRuntimeId(); } catch { return (IntPtr.Zero, IntPtr.Zero); }
        if (rid == null || rid.Length < 4 || rid[0] != 0x2A || (uint)rid[1] != (uint)(long)tree || rid[2] != 4) return (IntPtr.Zero, IntPtr.Zero);
        long h = (uint)rid[3] | (rid.Length > 4 ? (long)(uint)rid[4] << 32 : 0);
        var item = (IntPtr)h;
        return (tree, item);
    }

    /// Win32 list (SysListView32): row index from the RuntimeId [0x2A, hwnd, 4, index].
    static (IntPtr lv, int index) ListItemHandle(IUIAutomationElement e)
    {
        if (Role(e) != "ListItem") return (IntPtr.Zero, -1);
        var lv = NativeAncestor(e);
        if (lv == IntPtr.Zero || Native.Class(lv) != "SysListView32") return (IntPtr.Zero, -1);
        int[] rid;
        try { rid = (int[])e.GetRuntimeId(); } catch { return (IntPtr.Zero, -1); }
        if (rid == null || rid.Length != 4 || rid[0] != 0x2A || (uint)rid[1] != (uint)(long)lv || rid[2] != 4) return (IntPtr.Zero, -1);
        return (lv, rid[3]);
    }

    /// Selection of a Win32 tree item or list view row with notification to the program.
    /// List view: like the keyboard. The focus goes to the neighbouring row (without selecting it), then Down/Up is sent
    /// to the list: the list selects the row itself and tells the program what a key press tells it. Real case
    /// 27.11.2026: after LVM_SETITEMSTATE alone the detail view of the program stayed on the old row; the arrow key
    /// worked. Mouse messages were not reliable (a posted click missed the row in one list of the test window and
    /// cleared the selection). A row that is already the only selected one: "none". Fallback: LVM_SETITEMSTATE as before.
    /// Tree: TVM_SELECTITEM (sends TVN_SELCHANGING/TVN_SELCHANGED to the program).
    static string NativeSelect(IUIAutomationElement e, out Func<bool?> isSel)
    {
        var (tree, item) = TreeItemHandle(e);
        if (item != IntPtr.Zero)
        {
            isSel = () => Native.Send(tree, Native.TVM_GETNEXTITEM, 9, 0, 1000) == item;
            if (isSel() == true) return "none";
            Native.Send(tree, Native.TVM_SELECTITEM, 9 /* TVGN_CARET */, (long)item, 3000);
            return "TVM_SELECTITEM";
        }
        var (lv, idx) = ListItemHandle(e);
        if (idx >= 0) return ListViewSelectRow(lv, idx, out isSel);
        isSel = null;
        return null;
    }

    /// Select one row of a Win32 list view like the keyboard (focus the neighbour, arrow key); LVM_SETITEMSTATE only if that
    /// fails (the program is then not notified: the method says so). null: nothing worked.
    static string ListViewSelectRow(IntPtr lv, int idx, out Func<bool?> isSel)
    {
        {
            const uint SEL = 0x2, FOC = 0x1;
            isSel = () => ((long)Native.Send(lv, Native.LVM_GETITEMSTATE, idx, SEL, 1000) & SEL) != 0;
            bool only() { var s2 = Native.ListViewSelected(lv, 2); return s2.Count == 1 && s2[0] == idx; }
            if (only()) return "none";
            int count = (int)(long)Native.Send(lv, Native.LVM_GETITEMCOUNT, 0, 0, 1000);
            if (count > 1)
            {
                // focus (not selection) to the neighbour row, then the arrow key: the list moves focus and selection to
                // the row and deselects the others itself, as on a key press
                int nb = idx > 0 ? idx - 1 : idx + 1;
                int vk = idx > 0 ? 0x28 /* VK_DOWN */ : 0x26 /* VK_UP */;
                if (Native.ListViewSetState(lv, nb, FOC, FOC))
                {
                    Native.PostKey(lv, vk);
                    string km = (vk == 0x28 ? "VK_DOWN" : "VK_UP") + " from row " + nb + " (like the keyboard)";
                    if (Poll(() => only(), 1500)) { Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000); return km; }
                    // Focus still on the neighbour: the posted key is not processed yet (program busy). Never take the
                    // fallback then: the key would arrive later and move the selection one row further.
                    if ((int)(long)Native.Send(lv, Native.LVM_GETNEXTITEM, -1, 0x1 /* LVNI_FOCUSED */, 2000) == nb)
                    {
                        if (Poll(() => only(), 5000)) { Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000); return km; }
                        if ((int)(long)Native.Send(lv, Native.LVM_GETNEXTITEM, -1, 0x1, 2000) == nb)
                            return km + ", not processed yet (program busy): check list.selected";
                    }
                }
            }
            if (Native.ListViewSetState(lv, -1, 0, SEL) && Native.ListViewSetState(lv, idx, SEL | FOC, SEL | FOC))
            {
                Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000);
                return "LVM_SETITEMSTATE(" + idx + ")" + (count > 1 ? " (arrow key did not select)" : "");
            }
        }
        return null;
    }

    static bool Poll(Func<bool?> f, int ms)
    {
        var d = new Deadline(ms);
        while (true) { if (f() == true) return true; if (d.Over) return false; Thread.Sleep(40); }
    }

    /// Win32 radio button/checkbox with its own window: BM_CLICK (the control sets its state and sends
    /// BN_CLICKED to the dialog), then poll the state. UIA Select/Toggle take ~2 s there (measured 28.10.2026).
    /// Returns: null = not a Win32 button (take another path), true/false = BM_CLICK sent, state reached yes/no.
    /// After a BM_CLICK was sent, do not take a second path: a busy dialog will still process it later.
    static bool? BmClick(IUIAutomationElement e, Func<bool> done, int ms = 800)
    {
        var h = NativeHwnd(e);
        if (h == IntPtr.Zero || Native.Class(h) != "Button") return null;
        Native.PostMessage(h, Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        var dl = new Deadline(ms);
        while (!dl.Over) { if (done()) return true; Thread.Sleep(40); }
        return done();
    }

    static string DoSelect(IUIAutomationElement e, string role, out Func<bool?> want)
    {
        if (role == "ListItem" && ComboOfItem(e) is var cb && cb != IntPtr.Zero)
        {
            // Entry of a Win32 combo box list: SelectionItem.Select only moves the highlight in the drop-down list,
            // the field stays empty and the program is not told (real case 25.11.2026). Choose like the keyboard.
            Native.Send(cb, Native.CB_SHOWDROPDOWN, 0, 0, 2000);
            var m = ComboChoose(cb, S(e, P_Name), out var ci);
            want = () => Native.ComboCurSel(cb) == ci;
            return m;
        }
        var nm = NativeSelect(e, out var isSel);
        if (nm != null) { want = isSel; return nm; }
        if (role == "RadioButton" && B(e, P_HasSelItem))
        {
            var rp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem);
            want = () => rp.CurrentIsSelected != 0;
            if (rp.CurrentIsSelected != 0) return "none";
            if (BmClick(e, () => rp.CurrentIsSelected != 0) is bool) return "BM_CLICK";
        }
        // Tabs in Win32 property sheets: SelectionItem.Select only sets the highlight (issue 13).
        if (role == "TabItem")
        {
            var tabHwnd = NativeAncestor(e);
            if (tabHwnd != IntPtr.Zero && Native.Class(tabHwnd) == "SysTabControl32")
            {
                var sheet = Native.GetParent(tabHwnd);
                int idx = TabIndex(e);
                want = () => (long)Native.Send(tabHwnd, Native.TCM_GETCURSEL, 0, 0) == idx;
                if (idx >= 0 && (long)Native.Send(tabHwnd, Native.TCM_GETCURSEL, 0, 0) == idx) return "none";
                if (idx >= 0 && sheet != IntPtr.Zero && Native.GetDlgCtrlID(tabHwnd) == 0x3020 /* tab control of a property sheet */)
                {
                    Native.Send(sheet, Native.PSM_SETCURSEL, idx, 0);
                    return "PSM_SETCURSEL(" + idx + ")";
                }
                if (idx >= 0)
                {
                    // Tab control in an ordinary dialog: TCM_SETCURFOCUS changes the tab and sends TCN_SELCHANGING and
                    // TCN_SELCHANGE to the dialog like a click (PSM_SETCURSEL only works in property sheets; real case
                    // 26.11.2026: tab highlighted, page unchanged).
                    Native.Send(tabHwnd, Native.TCM_SETCURFOCUS, idx, 0, 3000);
                    return "TCM_SETCURFOCUS(" + idx + ")";
                }
            }
        }
        var sp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem) ?? throw new ToolError("no_pattern", role + " has no SelectionItem pattern");
        Fire(() => sp.Select());
        want = () => sp.CurrentIsSelected != 0;
        return "SelectionItem.Select";
    }

    /// Win32 combo box an entry belongs to: the list is a child of the combo box (UIA proxy) or a separate ComboLBox
    /// window while the list is open; in that case the combo box of the same process whose list it is.
    static IntPtr ComboOfItem(IUIAutomationElement e)
    {
        var h = NativeAncestor(e);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var c = Native.Class(h);
        if (c == "ComboBox") return h;
        if (c != "ComboLBox") return IntPtr.Zero;
        var p = Native.GetParent(h);
        if (p != IntPtr.Zero && Native.Class(p) == "ComboBox") return p;
        int pid = Native.Pid(h);
        foreach (var top in Wins.All().Where(x => x.Pid == pid))
            foreach (var cb in Native.ChildrenOfClass(top.H, "ComboBox"))
                if (Native.ComboList(cb) == h) return cb;
        return IntPtr.Zero;
    }

    /// Choose an entry of a Win32 combo box like the keyboard does: CB_SETCURSEL, then CBN_SELCHANGE to the parent
    /// (WM_COMMAND). CB_SETCURSEL alone changes only the display; the program keeps the old entry (real case 25.11.2026:
    /// group 11 shown, program still on group 10). Exact match first (case-insensitive), then exact after normalizing
    /// whitespace; no prefix match, a wrong entry is worse than an error.
    static string ComboChoose(IntPtr cb, string text, out int idx)
    {
        int n = Native.ComboCount(cb);
        var items = Enumerable.Range(0, Math.Min(n, 2000)).Select(i => Native.ComboItem(cb, i)).ToList();
        // CB_FINDSTRINGEXACT ignores case and returns the first hit; read the entries and decide exactly
        // more than 2000 entries or owner-drawn without texts: the system's case-insensitive search as before 0.6.1
        idx = n > 2000 || items.All(x => x == null) ? Native.ComboFindExact(cb, text) : Decide.ComboIndex(items, text);
        if (idx == -2)
            throw new ToolError("ambiguous_target", "Several entries match \"" + text + "\" except for case or spaces: give the exact text",
                new JsonObject { ["candidates"] = new JsonArray(items.Where(x => x != null && Decide.Norm(x) == Decide.Norm(text)).Select(x => (JsonNode)x).ToArray()) });
        if (idx < 0)
        {
            // all entries (real case 27.11.2026: only 40 of 60 minutes listed, read as a bug of the program)
            var av = new JsonArray();
            for (int i = 0; i < Math.Min(n, 500); i++) av.Add((JsonNode)(Native.ComboItem(cb, i) ?? "?"));
            throw new ToolError("not_found", "No entry \"" + text + "\" in the selection list (" + n + " entries)",
                new JsonObject { ["available"] = av, ["count"] = n, ["more"] = n > 500 ? n - 500 : null });
        }
        Native.Send(cb, Native.CB_SETCURSEL, idx, 0, 2000);
        var parent = Native.GetParent(cb);
        int ctl = Native.GetDlgCtrlID(cb);
        Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)((Native.CBN_SELCHANGE << 16) | (ctl & 0xFFFF)), cb);
        return "CB_SETCURSEL(" + idx + ") + CBN_SELCHANGE";
    }

    static int TabIndex(IUIAutomationElement e)
    {
        try
        {
            var parent = walker.GetParentElement(e);
            var c = walker.GetFirstChildElement(parent);
            int i = 0;
            while (c != null)
            {
                if (auto.CompareElements(c, e) != 0) return i;
                if (c.CurrentControlType == 50019) i++;
                c = walker.GetNextSiblingElement(c);
            }
        }
        catch { }
        return -1;
    }

    // ------------------------------------------------------------ Tool: menu (menu bar and context menu)

    static List<Win> Popups(int pid) => Wins.All().Where(x => x.Pid == pid && (x.IsMenu || IsXamlMenu(x))).ToList();

    /// XAML popup windows (WinUI 3, system XAML): menus of Notepad's menu bar and the Windows 11 context menu in File
    /// Explorer open in such a window instead of #32768. Tooltips use the same class, so only windows that hold a
    /// Menu or MenuItem count. Positive results are cached per window; negative ones for 300 ms (content still building).
    static readonly HashSet<string> XamlPopupClasses = new() { "Microsoft.UI.Content.PopupWindowSiteBridge", "Xaml_WindowedPopupClass" };
    static readonly Dictionary<IntPtr, (bool menu, long tick)> xamlMenuCache = new();
    static bool IsXamlMenu(Win x)
    {
        if (!XamlPopupClasses.Contains(x.Cls)) return false;
        lock (xamlMenuCache)
            if (xamlMenuCache.TryGetValue(x.H, out var c) && (c.menu || Environment.TickCount64 - c.tick < 300)) return c.menu;
        bool m = false;
        try
        {
            m = Walk(auto.ElementFromHandleBuildCache(x.H, cr), 80, 8, 40, 0, new Deadline(400), out _)
                .Any(n => Role(n.E) is "Menu" or "MenuItem");
        }
        catch { }
        lock (xamlMenuCache)
        {
            if (xamlMenuCache.Count > 200) xamlMenuCache.Clear();
            xamlMenuCache[x.H] = (m, Environment.TickCount64);
        }
        return m;
    }

    static Win WaitPopup(int pid, HashSet<IntPtr> known, int ms)
    {
        var dl = new Deadline(ms);
        while (!dl.Over)
        {
            var p = Popups(pid).FirstOrDefault(x => !known.Contains(x.H));
            if (p != null) { Thread.Sleep(60); return p; }
            Thread.Sleep(50);
        }
        return null;
    }

    static List<(IUIAutomationElement e, string name, bool enabled)> MenuItems(IntPtr popup)
    {
        var root = auto.ElementFromHandleBuildCache(popup, cr);
        bool xaml = XamlPopupClasses.Contains(Native.Class(popup));
        var nodes = Walk(root, 200, xaml ? 8 : 3, 100, 0, new Deadline(2000), out _);
        return nodes.Where(n => Role(n.E) == "MenuItem" || (xaml && Role(n.E) == "Button" && S(n.E, P_Name) != ""))
                    .Select(n => (n.E, S(n.E, P_Name), !(Get(n.E, P_Enabled) is bool b) || b)).ToList();
    }

    static (IUIAutomationElement e, string name, bool enabled)? PickItem(List<(IUIAutomationElement e, string name, bool enabled)> items, string want)
    {
        var n = Wins.Norm(want);
        var exact = items.Where(i => Wins.Norm(i.name) == n).ToList();
        if (exact.Count >= 1) return exact[0];
        var pre = items.Where(i => Wins.Norm(i.name).StartsWith(n)).ToList();
        if (pre.Count == 1) return pre[0];
        return null;
    }

    /// Close open menus of the program and wait until they are gone. Esc only if WM_CANCELMODE was not enough: the system
    /// reuses the #32768 window, a queued Esc then closed the NEXT menu right after it opened (measured 26.11.2026:
    /// menu listing, then menu path within 3 s -> element_gone).
    static void CloseMenus(Win w)
    {
        Native.Send(w.H, Native.WM_CANCELMODE, 0, 0, 1000);
        var d = new Deadline(300);
        while (Popups(w.Pid).Count > 0 && !d.Over) Thread.Sleep(30);
        foreach (var p in Popups(w.Pid))
        {
            Native.PostMessage(p.H, 0x0100, (IntPtr)0x1B, IntPtr.Zero);   // WM_KEYDOWN Esc
            if (!p.IsMenu) foreach (var c in Native.Children(p.H)) Native.PostMessage(c, 0x0100, (IntPtr)0x1B, IntPtr.Zero);
        }
        var d2 = new Deadline(700);
        while (Popups(w.Pid).Count > 0 && !d2.Over) Thread.Sleep(30);
    }

    /// Set as soon as the menu command itself was sent (VK_RETURN/Invoke on the last entry): from then on no retry.
    [ThreadStatic] static bool menuFired;

    public static JsonObject Menu(JsonObject a)
    {
        menuFired = false;
        try { return MenuOnce(a); }
        catch (Exception ex) when (!menuFired && (ex is COMException || ex is ToolError { Code: "element_gone" or "uia_error" }))
        {
            // Real case: first menu call after the program restarted failed with 0x80040201 (stale UIA element of the
            // menu bar), the identical second call worked. Nothing was executed yet, so one more attempt is safe.
            // 27.11.2026: right after a dialog of the program closed, the second attempt after 400 ms failed as well
            // (element_gone, 7 times in one test run); give the program 1.5 s.
            Log.Write("menu: " + ex.Message + ", second attempt");
            try { CloseMenus(Wins.Resolve(a["window"])); } catch { }
            Thread.Sleep(1500);
            try { return MenuOnce(a); }
            catch (ToolError te2) when (!menuFired && te2.Code is "element_gone" or "uia_error")
            {
                try { CloseMenus(Wins.Resolve(a["window"])); } catch { }
                te2.Extra ??= new JsonObject();
                te2.Extra["hint"] = "second attempt, nothing executed, menu closed";
                throw;
            }
            catch (COMException ex2) when (!menuFired)
            {
                try { CloseMenus(Wins.Resolve(a["window"])); } catch { }   // no empty popup left behind
                throw Com(ex2, "menu (second attempt, nothing executed, menu closed)");
            }
            catch (COMException ex2) { throw Com(ex2, "menu (after the command was sent, result unknown: check before repeating)"); }
        }
        catch (COMException ex) { throw Com(ex, "menu (after the command was sent, result unknown: check before repeating)"); }
    }

    static JsonObject MenuOnce(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        Guard(w);
        var path = (a["path"] as JsonArray)?.Select(x => x.GetValue<string>()).ToList();
        if (path == null || path.Count == 0) throw new ToolError("bad_args", "path missing, e.g. [\"Action\",\"All Tasks\",\"Export...\"]");
        int verifyMs = Math.Min(a.Int("verify_ms", 2500), 15000);
        var dl = new Deadline(Math.Min(a.Int("timeout_ms", 10000), 30000));
        var t0 = Stopwatch.StartNew();
        var steps = new JsonArray();
        if (Popups(w.Pid).Count > 0)
        {
            CloseMenus(w);
            var cd = new Deadline(1000);
            while (Popups(w.Pid).Count > 0 && !cd.Over) Thread.Sleep(50);
            steps.Add("closed old menu");
        }
        var kids0 = Native.ChildProcesses(w.Pid).Select(x => x.pid).ToHashSet();
        if (Blocking(w) is JsonArray blk)
            throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): close it first",
                new JsonObject { ["blocking_windows"] = blk });
        var before = Wins.All();
        var known = Popups(w.Pid).Select(x => x.H).ToHashSet();
        Win popup = null;
        int start;

        if (a["context"] != null)
        {
            IUIAutomationElement e = null; string cid = null;
            try { e = Ready(w, a["context"], dl, Math.Min(a.Int("timeout_ms", 10000), 30000), true, out cid); }
            catch (ToolError te) when (te.Code == "not_found")
            {
                // NativeRow outside the filter: an exception inside a when filter would be swallowed (ambiguous_target)
                if (NativeRow(w, a["context"]) is not { } nr) throw;
                // Row only visible natively: select it, then WM_CONTEXTMENU at the row's point
                steps.Add(NativeRowSelect(nr.lv, nr.idx) ? "LVM_SETITEMSTATE(" + nr.idx + ", native)" : "native selection unconfirmed");
                var pt = Native.ListViewItemPoint(nr.lv, nr.idx);
                var lp = pt is { } p0 ? (IntPtr)(((p0.Y & 0xFFFF) << 16) | (p0.X & 0xFFFF)) : (IntPtr)(-1);
                Native.PostMessage(nr.lv, Native.WM_CONTEXTMENU, nr.lv, lp);
                steps.Add("WM_CONTEXTMENU " + (pt is { } p1 ? "(" + p1.X + "," + p1.Y + ")" : "(-1,-1)") + " to SysListView32");
                popup = WaitPopup(w.Pid, known, 1500);
                if (popup == null && Native.ListViewRowClient(nr.lv, nr.idx) is Native.POINT cp)
                {
                    Native.PostClick(nr.lv, cp, true);
                    steps.Add("right click (" + cp.X + "," + cp.Y + ") to SysListView32");
                    popup = WaitPopup(w.Pid, known, 2500);
                }
                if (popup == null) throw new ToolError("menu_not_opened", "Context menu of the row did not open", new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) });
            }
            if (e != null) popup = OpenContext(w, e, known, steps, a.Str("context_method"));
            start = 0;
            if (popup == null)
                throw new ToolError("menu_not_opened", "Context menu did not open (ShowContextMenu and WM_CONTEXTMENU)",
                    new JsonObject { ["steps"] = steps, ["target"] = Describe(e, cid), ["blocking_windows"] = Blocking(w, true) });
        }
        else if (a.Str("method") != "uia" && NativeBarOpen(w, path[0], known, steps) is Win np)
        {
            // Win32 menu bar with a unique mnemonic: opened natively like Alt+letter, no UIA call into the program
            if (path.Count == 1) return PopupListing(w, np, steps, a, t0);
            popup = np;
            start = 1;
        }
        else
        {
            // Menu bar: first path element as a MenuItem under a MenuBar (MMC: command bar)
            var root = Root(w);
            IUIAutomationElement top = null;
            var nodes = Walk(root, 600, 6, 80, 0, dl, out _, e2 => Role(e2) == "MenuItem" && Wins.Norm(S(e2, P_Name)) == Wins.Norm(path[0]));
            top = nodes.Select(n => n.E).LastOrDefault(e2 => Role(e2) == "MenuItem" && Wins.Norm(S(e2, P_Name)) == Wins.Norm(path[0]));
            bool popupButton = false;
            if (top == null)
            {
                // WPF UIs (Server Manager): "Manage" (German UI: "Verwalten") is an expandable button, deep in the tree
                try
                {
                    var f = Search(w, new JsonObject { ["name"] = path[0] }, new Deadline(Math.Max(1000, 8000)), 6, out _);
                    top = f.Select(x => x.e).FirstOrDefault(x => (Role(x) == "Button" || Role(x) == "SplitButton" || Role(x) == "MenuItem") && B(x, P_HasExpand));
                    popupButton = top != null && Role(top) != "MenuItem";
                }
                catch (ToolError) { }
            }
            if (popupButton && path.Count > 1)
            {
                var xp = Pat<IUIAutomationExpandCollapsePattern>(top, PT_Expand);
                Fire(() => xp.Expand());
                steps.Add(path[0] + ": Expand (popup button)");
                var wr0 = UiaMenuPath(w, top, path, steps, before, verifyMs, t0, a);
                if (wr0 != null) return wr0;
                throw new ToolError("menu_not_opened", "Popup of \"" + path[0] + "\" has no matching entry", new JsonObject { ["steps"] = steps });
            }
            if (top == null)
            {
                var bar = nodes.Where(n => Role(n.E) == "MenuItem").Select(n => S(n.E, P_Name)).Distinct().Take(30);
                throw new ToolError("not_found", "Menu \"" + path[0] + "\" not in the menu bar",
                    new JsonObject { ["available"] = new JsonArray(bar.Select(x => (JsonNode)x).ToArray()) });
            }
            if (path.Count == 1)
            {
                // Only a menu name: open it and return its entries (before: "unchanged" while the menu stood open).
                // A menu bar entry without a submenu is a command: invoke it and verify as before.
                if (B(top, P_HasExpand) && !popupButton)
                {
                    // Expand, if needed Invoke (a Win32 menu bar item does not always open on Expand). If OpenSub had to
                    // invoke and no menu appeared, the item was a command: verify that, never invoke a second time.
                    var p1 = OpenTop(w, top, known, steps, path[0], out bool invoked);
                    if (p1 == null && invoked)
                    {
                        // A menu bar entry with ExpandCollapse is a menu, Invoke only opens it: nothing was executed
                        CloseMenus(w);
                        throw new ToolError("menu_not_opened", "Menu \"" + path[0] + "\" did not open (nothing was executed)",
                            new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) });
                    }
                    if (p1 == null)
                    {
                        // No Win32 popup (WPF/UIA menu): list the UIA children of the expanded item, then collapse it
                        var kids = Walk(Cached(top), 200, 4, 100, 0, new Deadline(1500), out _).Skip(1)
                            .Where(n => Role(n.E) == "MenuItem").Select(n => (JsonNode)new JsonObject
                                { ["name"] = Decide.MenuText(S(n.E, P_Name)), ["enabled"] = !(Get(n.E, P_Enabled) is bool b0) || b0 }).ToArray();
                        try { var cp = Pat<IUIAutomationExpandCollapsePattern>(top, PT_Expand); Fire(() => cp.Collapse()); } catch { }
                        CloseMenus(w);
                        if (kids.Length == 0)
                            throw new ToolError("menu_not_opened", "Menu \"" + path[0] + "\" did not open (nothing was executed)",
                                new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) });
                        return new JsonObject
                        {
                            ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = "menu_opened", ["items"] = new JsonArray(kids),
                            ["menu_open"] = false, ["ms"] = t0.ElapsedMilliseconds,
                        };
                    }
                    if (p1 != null) return PopupListing(w, p1, steps, a, t0);
                }
                menuFired = true;
                var m = DoInvoke(top, null);
                var v1 = WaitEffect(w, before, verifyMs, null, Signature(w.H));
                return new JsonObject { ["path"] = a["path"].DeepClone(), ["method"] = m, ["effect"] = v1.Effect, ["ms"] = t0.ElapsedMilliseconds };
            }
            popup = B(top, P_HasExpand) ? OpenTop(w, top, known, steps, path[0], out _) : OpenSub(top, w.Pid, known, steps, path[0]);
            start = 1;
            if (popup == null)
            {
                // WPF/UIA menus: no #32768 window; the items hang as UIA children under the expanded menu item
                var wr = UiaMenuPath(w, top, path, steps, before, verifyMs, t0, a);
                if (wr != null) return wr;
                CloseMenus(w);
                throw new ToolError("menu_not_opened", "Menu \"" + path[0] + "\" did not open",
                    new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) });
            }
        }

        for (int i = start; i < path.Count; i++)
        {
            known.Add(popup.H);
            bool last = i == path.Count - 1;
            // Path 1: the popup's HMENU (Win32 menus): highlight the item via MN_SELECTITEM, then Right arrow or Enter
            //    to the menu window. This is the menu's own keyboard handling, without mouse and without focus change.
            var entries = Native.MenuEntries(popup.H);
            // A freshly opened popup can have no readable entries yet; UIA on it then failed with 0x80040201
            // (measured 25.11.2026, first menu call after a restart and after 35 min idle). Wait for them briefly.
            var md = new Deadline(popup.IsMenu ? 1000 : 0);
            while ((entries == null || !entries.Any(x => x.Text != "")) && !md.Over) { Thread.Sleep(80); entries = Native.MenuEntries(popup.H); }
            if (popup.IsMenu && entries != null && entries.Count > 0 && entries.Any(x => x.Text != ""))
            {
                var want = Wins.Norm(path[i]);
                var cands = entries.Where(x => !x.Separator && Wins.Norm(x.Text) == want).ToList();
                if (cands.Count == 0) cands = entries.Where(x => !x.Separator && Wins.Norm(x.Text).StartsWith(want)).ToList();
                if (cands.Count != 1)
                {
                    CloseMenus(w);
                    throw new ToolError(cands.Count == 0 ? "not_found" : "ambiguous_target",
                        "Menu item \"" + path[i] + "\" " + (cands.Count == 0 ? "missing" : "ambiguous"),
                        new JsonObject
                        {
                            ["available"] = new JsonArray(entries.Where(x => !x.Separator).Select(x => (JsonNode)(x.Text.Split('\t')[0] + (x.Disabled ? " (disabled)" : "") + (x.Sub ? " >" : ""))).ToArray()),
                            ["steps"] = steps,
                        });
                }
                var en = cands[0];
                if (en.Disabled)
                {
                    CloseMenus(w);
                    throw new ToolError("disabled", "Menu item \"" + en.Text + "\" is disabled", new JsonObject { ["steps"] = steps });
                }
                if (!Native.TrySend(popup.H, Native.MN_SELECTITEM, en.Pos, 0, 1000, out _))
                {
                    // not delivered: Enter/Right below would act on whatever entry is highlighted
                    CloseMenus(w);
                    throw new ToolError("hung", "The menu did not answer (program busy or hung); nothing was chosen", new JsonObject { ["steps"] = steps });
                }
                if (last && en.Sub)
                {
                    // The path ends at a submenu (real case 27.11.2026: a "set state" entry with ON/OFF): open it and list its
                    // entries like for a single menu name; Enter would only open it and kraft reported "menu_closed".
                    Native.PostMessage(popup.H, 0x0100, (IntPtr)0x27, IntPtr.Zero);
                    Native.PostMessage(popup.H, 0x0101, (IntPtr)0x27, (IntPtr)unchecked((int)0xC0000001));
                    steps.Add(en.Text.Split('\t')[0] + ": MN_SELECTITEM(" + en.Pos + ") + VK_RIGHT (submenu)");
                    var sp = WaitPopup(w.Pid, known, 2000);
                    if (sp == null) { CloseMenus(w); throw new ToolError("menu_not_opened", "Submenu \"" + en.Text + "\" did not open", new JsonObject { ["steps"] = steps }); }
                    return PopupListing(w, sp, steps, a, t0);
                }
                var vk = (IntPtr)(last ? 0x0D : 0x27);
                if (last) menuFired = true;
                Native.PostMessage(popup.H, 0x0100, vk, IntPtr.Zero);
                Native.PostMessage(popup.H, 0x0101, vk, (IntPtr)unchecked((int)0xC0000001));
                steps.Add(en.Text.Split('\t')[0] + ": MN_SELECTITEM(" + en.Pos + ") + " + (last ? "VK_RETURN" : "VK_RIGHT"));
                if (!last)
                {
                    if (!en.Sub) { CloseMenus(w); throw new ToolError("bad_args", "\"" + en.Text + "\" has no submenu", new JsonObject { ["steps"] = steps }); }
                    popup = WaitPopup(w.Pid, known, 2000);
                    if (popup == null) { CloseMenus(w); throw new ToolError("menu_not_opened", "Submenu \"" + en.Text + "\" did not open", new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) }); }
                }
                continue;
            }
            // Path 2: UIA (e.g. menus without HMENU)
            var items = MenuItems(popup.H);
            var pick = PickItem(items, path[i]);
            if (pick == null)
            {
                CloseMenus(w);
                throw new ToolError("not_found", "Menu item \"" + path[i] + "\" missing",
                    new JsonObject { ["available"] = new JsonArray(items.Select(x => (JsonNode)(x.name + (x.enabled ? "" : " (disabled)"))).ToArray()), ["steps"] = steps });
            }
            var it = pick.Value;
            if (!it.enabled)
            {
                CloseMenus(w);
                throw new ToolError("disabled", "Menu item \"" + it.name + "\" is disabled", new JsonObject { ["steps"] = steps });
            }
            if (!last)
            {
                // a command in the middle of the path would be executed by OpenSub's Invoke fallback: refuse it, like the
                // Win32 path does (entries of an open popup that have a submenu expose ExpandCollapse)
                if (!B(it.e, P_HasExpand))
                {
                    CloseMenus(w);
                    throw new ToolError("bad_args", "Menu item \"" + it.name + "\" is a command, not a submenu, but the path continues after it; nothing was executed",
                        new JsonObject { ["steps"] = steps });
                }
                popup = OpenSub(it.e, w.Pid, known, steps, it.name);
                if (popup == null)
                {
                    CloseMenus(w);
                    throw new ToolError("menu_not_opened", "Submenu \"" + it.name + "\" did not open", new JsonObject { ["steps"] = steps });
                }
            }
            else
            {
                menuFired = true;
                var m = DoInvoke(it.e, null);
                steps.Add(it.name + ": " + m);
            }
        }
        var closedSince = new Stopwatch();
        // After the menu closed, keep watching for a window: dialogs of slow programs appear seconds later (real case
        // 26.11.2026: "element_gone"/no dialog on the first call, the window came later). Default 1.5 s, with an explicit
        // verify_ms up to that time (before 0.6.2: 0.7 s, then "menu_closed").
        int quietMs = a["verify_ms"] != null ? Math.Max(700, verifyMs - 300) : 1500;
        var v = WaitEffect(w, before, Math.Max(verifyMs, quietMs + 300), () =>
        {
            if (Popups(w.Pid).Count > 0) { closedSince.Reset(); return false; }
            if (!closedSince.IsRunning) closedSince.Start();
            return closedSince.ElapsedMilliseconds > quietMs ? true : false;
        }, null);
        // The command started another program (separate EXE): its window can take seconds (real case: "Configure"
        // started a separate configuration program, kraft reported "unchanged"). Wait for it instead of reporting "menu_closed".
        if (v.Effect != "window_opened" && v.Effect != "window_closed")
        {
            var kids = Native.ChildProcesses(w.Pid).Where(x => !kids0.Contains(x.pid)).ToList();
            if (kids.Count > 0)
            {
                var kp = kids.Select(x => x.pid).ToHashSet();
                var kdl = new Deadline(Math.Max(verifyMs, 12000));   // WPF programs need more than 5 s (27.11.2026)
                List<Win> kw = new();
                while (!kdl.Over && (kw = Wins.All().Where(x => kp.Contains(x.Pid)).ToList()).Count == 0) Thread.Sleep(200);
                if (kw.Count > 0) { v.Effect = "window_opened"; v.Opened = kw; }
                else v.Effect = "process_started";
                steps.Add("started " + string.Join(", ", kids.Select(x => x.exe)));
            }
        }
        // The command ran, but a menu window is still shown (real case: a configuration program opened, an empty popup of the caller stayed
        // visible): it is a leftover, close it.
        if (Popups(w.Pid).Count > 0)
        {
            CloseMenus(w);
            var cd2 = new Deadline(800);
            while (Popups(w.Pid).Count > 0 && !cd2.Over) Thread.Sleep(50);
            steps.Add("closed leftover menu window");
        }
        var res = new JsonObject
        {
            ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = v.Effect,
            ["menu_open"] = Popups(w.Pid).Count > 0, ["ms"] = t0.ElapsedMilliseconds,
        };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened.Where(x => !x.IsMenu), 8);
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => !x.IsMenu).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
        if ((v.Effect == "changed" || v.Effect == "unchanged") && !(bool)res["menu_open"]) res["effect"] = "menu_closed";
        HiddenOpened(before, res);
        return res;
    }

    /// Menu path via UIA children (WPF): expand the menu item, find the next entry under it, Invoke the last one.
    static JsonObject UiaMenuPath(Win w, IUIAutomationElement top, List<string> path, JsonArray steps, List<Win> before,
                                  int verifyMs, Stopwatch t0, JsonObject a)
    {
        var cur = top;
        for (int i = 1; i < path.Count; i++)
        {
            IUIAutomationElement next = null;
            var dl = new Deadline(2500);
            while (next == null && !dl.Over)
            {
                var cands = Walk(Cached(cur), 200, 4, 100, 0, new Deadline(800), out _).Skip(1).Select(n => n.E).ToList();
                // WPF popups are separate top-level windows of the same process (not #32768)
                var bh = before.Select(x => x.H).ToHashSet();
                foreach (var pw in Wins.All().Where(x => x.Pid == w.Pid && !bh.Contains(x.H)))
                    try { cands.AddRange(Walk(auto.ElementFromHandleBuildCache(pw.H, cr), 300, 12, 100, 0, new Deadline(1500), out _).Select(n => n.E)); } catch { }
                bool item(IUIAutomationElement x) => Role(x) == "MenuItem" || Role(x) == "Button" || Role(x) == "Hyperlink";
                next = cands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)) == Wins.Norm(path[i]))
                    ?? cands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)).StartsWith(Wins.Norm(path[i])));
                if (next == null) Thread.Sleep(100);
            }
            if (next == null)
            {
                // Entries were there, only the wanted one is missing (WinForms drop-down, real case 26.11.2026): say so
                // with the entries instead of "menu_not_opened"
                var names = new List<string>();
                try
                {
                    var bh2 = before.Select(x => x.H).ToHashSet();
                    foreach (var pw in Wins.All().Where(x => x.Pid == w.Pid && !bh2.Contains(x.H)))
                        names.AddRange(Walk(auto.ElementFromHandleBuildCache(pw.H, cr), 300, 12, 100, 0, new Deadline(1000), out _)
                            .Where(n => Role(n.E) == "MenuItem").Select(n => S(n.E, P_Name)));
                    if (names.Count == 0)
                        names.AddRange(Walk(Cached(cur), 200, 4, 100, 0, new Deadline(800), out _).Skip(1).Where(n => Role(n.E) == "MenuItem").Select(n => S(n.E, P_Name)));
                }
                catch { }
                if (names.Count > 0)
                {
                    CloseMenus(w);
                    throw new ToolError("not_found", "Menu item \"" + path[i] + "\" missing",
                        new JsonObject { ["available"] = new JsonArray(names.Distinct().Select(x => (JsonNode)x).ToArray()), ["steps"] = steps });
                }
                steps.Add(path[i] + ": not found under UIA menu item");
                return null;
            }
            if (i < path.Count - 1)
            {
                var ep = Pat<IUIAutomationExpandCollapsePattern>(next, PT_Expand);
                if (ep != null) { Fire(() => ep.Expand()); steps.Add(S(next, P_Name) + ": Expand (UIA)"); }
                else { menuFired = true; steps.Add(S(next, P_Name) + ": " + DoInvoke(next, null)); }
                cur = next;
            }
            else { menuFired = true; steps.Add(S(next, P_Name) + ": " + DoInvoke(next, null) + " (UIA)"); }
        }
        var v = WaitEffect(w, before, verifyMs, null, null);
        var res = new JsonObject { ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = v.Effect, ["ms"] = t0.ElapsedMilliseconds };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened.Where(x => !x.IsMenu), 8);
        return res;
    }

    /// Open a menu of the Win32 menu bar natively (WM_SYSCOMMAND SC_KEYMENU with the mnemonic, like Alt+letter).
    /// Null: no Win32 menu bar, no unique mnemonic, disabled, or no popup appeared (then the UIA path runs).
    static Win NativeBarOpen(Win w, string name, HashSet<IntPtr> known, JsonArray steps)
    {
        var bar = Native.MenuBar(w.H);
        if (bar == null) return null;
        int bi = Decide.BarMenuByMnemonic(bar.Select(x => x.Text).ToList(), name);
        if (bi < 0 || !bar[bi].Popup || bar[bi].Disabled) return null;
        var m = Decide.Mnemonic(bar[bi].Text);
        Native.OpenBarMenu(w.H, m);
        steps.Add(name + ": SC_KEYMENU('" + m + "')");
        var p = WaitPopup(w.Pid, known, 1500);
        if (p != null) return p;
        CloseMenus(w);
        steps.Add(name + ": no popup, UIA path");
        return null;
    }

    /// Entries of an open popup as the result of a menu call (path ends at a menu); closes it unless keep_open.
    static JsonObject PopupListing(Win w, Win p1, JsonArray steps, JsonObject a, Stopwatch t0)
    {
        var items = new JsonArray();
        var ents = Native.MenuEntries(p1.H);
        var md = new Deadline(1000);
        while ((ents == null || !ents.Any(x => x.Text != "")) && !md.Over) { Thread.Sleep(80); ents = Native.MenuEntries(p1.H); }
        if (ents != null && ents.Any(x => x.Text != ""))
            foreach (var en in ents.Where(x => !x.Separator))
            {
                var parts = en.Text.Split('\t');
                items.Add(new JsonObject { ["name"] = Decide.MenuText(parts[0]), ["shortcut"] = parts.Length > 1 ? parts[1] : null,
                    ["enabled"] = !en.Disabled, ["submenu"] = en.Sub ? true : null, ["id"] = en.Id });
            }
        else
            foreach (var it in MenuItems(p1.H)) items.Add(new JsonObject { ["name"] = it.name, ["enabled"] = it.enabled });
        bool keep = a.Bool("keep_open", false);
        if (!keep) { CloseMenus(w); steps.Add("closed again (keep_open:false)"); }
        var path = (a["path"] as JsonArray)?.Select(x => "\"" + x.GetValue<string>() + "\"") ?? Enumerable.Empty<string>();
        return new JsonObject
        {
            ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = "menu_opened", ["items"] = items,
            ["menu_open"] = keep, ["hint"] = "Choose an entry with the full path, e.g. [" + string.Join(", ", path) + ", \"<entry>\"]",
            ["ms"] = t0.ElapsedMilliseconds,
        };
    }

    /// Open a menu of the menu bar, a second time if the first try showed nothing. Opening executes no command (the entry
    /// has ExpandCollapse = it is a menu). Win32 menu bars of windows in the background did not always open on the first
    /// Expand/Invoke (measured 26.11.2026 with a 32-bit test window and in 0.5.0 as well).
    static Win OpenTop(Win w, IUIAutomationElement top, HashSet<IntPtr> known, JsonArray steps, string name, out bool invoked)
    {
        var p = OpenSub(top, w.Pid, known, steps, name, out invoked);
        if (p != null) return p;
        CloseMenus(w);
        Thread.Sleep(300);
        steps.Add(name + ": second attempt");
        p = OpenSub(Cached(top), w.Pid, known, steps, name, out var inv2);
        invoked |= inv2;
        return p;
    }

    static Win OpenSub(IUIAutomationElement item, int pid, HashSet<IntPtr> known, JsonArray steps, string name) =>
        OpenSub(item, pid, known, steps, name, out _);

    static Win OpenSub(IUIAutomationElement item, int pid, HashSet<IntPtr> known, JsonArray steps, string name, out bool invoked)
    {
        invoked = false;
        var ep = Pat<IUIAutomationExpandCollapsePattern>(item, PT_Expand);
        if (ep != null)
        {
            try { Fire(() => ep.Expand()); steps.Add(name + ": Expand"); }
            catch (Exception ex) { steps.Add(name + ": Expand " + ex.GetType().Name); }
            var p = WaitPopup(pid, known, 1500);
            if (p != null) return p;
        }
        invoked = true;
        try { var m = DoInvoke(item, null); steps.Add(name + ": " + m); }
        catch (Exception ex) { steps.Add(name + ": Invoke " + ex.GetType().Name); return null; }
        return WaitPopup(pid, known, 1500);
    }

    static Win OpenContext(Win w, IUIAutomationElement e, HashSet<IntPtr> known, JsonArray steps, string how = null)
    {
        // Win32 tree/list: select the item natively, then WM_CONTEXTMENU (-1,-1) like Shift+F10
        Func<bool?> isSel = null;
        var nm = how == "uia" ? null : NativeSelect(e, out isSel);
        if (nm != null)
        {
            steps.Add(nm);
            var sd = new Deadline(1500);
            while (isSel() != true && !sd.Over) Thread.Sleep(40);
            var hc = NativeAncestor(e);
            // With the item's point: MMC then makes the result list the active view (with -1,-1 the folder menu appears)
            IntPtr lp = (IntPtr)(-1);
            string at = "(-1,-1)";
            if (Get(Cached(e), P_Rect) is double[] r && r.Length == 4 && r[2] > 0)
            {
                int cx = (int)(r[0] + Math.Min(r[2] / 2, 40)), cy = (int)(r[1] + r[3] / 2);
                lp = how == "log" ? Native.ScreenLParam(hc, cx, cy) : (IntPtr)(((cy & 0xFFFF) << 16) | (cx & 0xFFFF));
                at = "(" + cx + "," + cy + (how == "log" ? " phys->log)" : ")");
            }
            Native.PostMessage(hc, Native.WM_CONTEXTMENU, hc, lp);
            steps.Add("WM_CONTEXTMENU " + at + " to " + Native.Class(hc));
            var p0 = WaitPopup(w.Pid, known, 1500);
            if (p0 != null) return p0;
            if (RightClick(w, e, hc, known, steps) is Win rc) return rc;
        }
        try
        {
            var e3 = (IUIAutomationElement3)e;
            Fire(() => e3.ShowContextMenu());
            steps.Add("ShowContextMenu");
            var p = WaitPopup(w.Pid, known, 3000);
            if (p != null) return p;
        }
        catch (Exception ex) when (ex is ToolError || ex is InvalidOperationException) { steps.Add("ShowContextMenu: " + ex.Message); }
        catch (InvalidCastException) { steps.Add("ShowContextMenu not available"); }
        // Fallback: select the element, then WM_CONTEXTMENU with (-1,-1) = "via keyboard" to the control
        if (B(e, P_HasSelItem)) { try { var sp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem); Fire(() => sp.Select()); Thread.Sleep(150); steps.Add("Select"); } catch { } }
        var h = NativeAncestor(e);
        if (h == IntPtr.Zero) return null;
        Native.PostMessage(h, Native.WM_CONTEXTMENU, h, (IntPtr)(-1));
        steps.Add("WM_CONTEXTMENU to " + Native.Class(h));
        var p2 = WaitPopup(w.Pid, known, 2000);
        if (p2 != null || nm != null) return p2;   // tree/list rows had the right click already
        return RightClick(w, e, h, known, steps);
    }

    /// Control and client point to click an element at: list view rows and tree items natively (exact item rectangle),
    /// otherwise the center of the UIA rectangle of a control with its own window. Null: no window or no rectangle.
    static (IntPtr ctl, Native.POINT pt)? RowPoint(IUIAutomationElement e)
    {
        var (lv, idx) = ListItemHandle(e);
        if (idx >= 0) return Native.ListViewRowClient(lv, idx) is Native.POINT p ? (lv, p) : null;
        var (tree, item) = TreeItemHandle(e);
        if (item != IntPtr.Zero) return Native.TreeItemClient(tree, item) is Native.POINT q ? (tree, q) : null;
        var ctl = NativeAncestor(e);
        if (ctl == IntPtr.Zero || Get(Cached(e), P_Rect) is not double[] r || r.Length != 4 || r[2] <= 0) return null;
        return (ctl, Native.ClientPoint(ctl, (int)(r[0] + r[2] / 2), (int)(r[1] + r[3] / 2)));
    }

    /// Right click on the element in the background (button down/up posted to its control): programs that open the
    /// context menu only on NM_RCLICK or WM_RBUTTONUP (real case 27.11.2026: alarm list, neither WM_CONTEXTMENU nor
    /// ShowContextMenu worked). Opening a context menu executes nothing.
    static Win RightClick(Win w, IUIAutomationElement e, IntPtr ctl0, HashSet<IntPtr> known, JsonArray steps)
    {
        if (RowPoint(e) is not (IntPtr ctl, Native.POINT cp)) return null;
        Native.PostClick(ctl, cp, true);
        steps.Add("right click (" + cp.X + "," + cp.Y + ") to " + Native.Class(ctl));
        return WaitPopup(w.Pid, known, 2500);
    }

    /// Diagnostics: time for repeated Current queries of an element (no action).
    public static JsonObject Probe(JsonObject a)
    {
        var w = Wins.Resolve(a["window"]);
        var e = Cached(One(w, a["target"], new Deadline(5000), out var id));
        var arr = new JsonArray();
        for (int i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            var v = e.GetCurrentPropertyValue(P_Expand);
            arr.Add(sw.ElapsedMilliseconds + "ms expand=" + v);
            sw.Restart();
            var n = e.CurrentName;
            arr.Add(sw.ElapsedMilliseconds + "ms name");
        }
        var h = NativeAncestor(e);
        arr.Add("ancestor hwnd=" + (long)h + " class=" + (h != IntPtr.Zero ? Native.Class(h) : ""));
        var lp = Pat<IUIAutomationLegacyIAccessiblePattern>(e, PT_Legacy);
        try { arr.Add("legacy childId=" + (lp == null ? "no pattern" : lp.CurrentChildId.ToString())); } catch (Exception ex) { arr.Add("legacy err " + ex.Message); }
        try { var rid = (int[])e.GetRuntimeId(); arr.Add("runtimeId=" + string.Join(",", rid.Select(x => "0x" + x.ToString("X")))); } catch (Exception ex) { arr.Add("rid err " + ex.Message); }
        if (h != IntPtr.Zero) arr.Add("caret=0x" + ((long)Native.Send(h, Native.TVM_GETNEXTITEM, 9, 0, 1000)).ToString("X") + " root=0x" + ((long)Native.Send(h, Native.TVM_GETNEXTITEM, 0, 0, 1000)).ToString("X"));
        try { arr.Add("framework=" + e.CurrentFrameworkId + " provider=" + e.CurrentProviderDescription); } catch { }
        return new JsonObject { ["probe"] = arr };
    }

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

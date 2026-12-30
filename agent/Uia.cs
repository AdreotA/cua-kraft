using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

static class J
{
    // Numbers and truth values also as text ("300", "true"); anything else is named instead of failing as an internal error.
    public static int Int(this JsonObject o, string k, int d) =>
        o?[k] is not JsonNode n ? d : Decide.ArgLong(n) is long v and >= int.MinValue and <= int.MaxValue ? (int)v : throw Bad(k, "a whole number", n);
    public static bool Bool(this JsonObject o, string k, bool d) => o.Flag(k) ?? d;
    public static bool? Flag(this JsonObject o, string k) =>
        o?[k] is not JsonNode n ? null : Decide.ArgBool(n) ?? throw Bad(k, "true or false", n);

    /// Texts that select a window or an element: a number counts as its text. {"aid": 1157} was dropped without a word
    /// before, and the selector then matched every element.
    static readonly HashSet<string> SelectorTexts = new() { "name", "name_contains", "aid", "role", "class", "title", "title_contains", "process", "ref", "id" };
    public static string Str(this JsonObject o, string k) =>
        o?[k] is not JsonValue v ? null : v.TryGetValue<string>(out var s) ? s : SelectorTexts.Contains(k) ? Decide.ArgText(v) : null;

    /// A criterion that is neither text nor a number must not be ignored: the selector would match more than was asked for.
    public static void CheckTexts(this JsonObject o)
    {
        if (o.BadText() is string k) throw Bad(k, "text", o[k]);
    }

    /// ID of an element that a selector names: "e12", {"id":"e12"} as results write it, or {"ref":"e12"}.
    public static string RefOf(JsonNode sel) =>
        sel is JsonObject o ? o.Str("id") ?? o.Str("ref") : sel is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// Element and window selectors: an unknown field ({"role":"Button","text":"Cancel"}) must not be ignored either. An
    /// object taken from a result carries other fields as well; its ID or handle is enough.
    public static void CheckElement(this JsonObject o)
    {
        if (RefOf(o) == null) o.CheckFields("id", "ref", "name", "name_contains", "aid", "role", "class", "index", "within", "max_elements", "max_children");
        (o["within"] as JsonObject)?.CheckElement();
    }
    public static void CheckWindow(this JsonObject o)
    {
        if (o["hwnd"] is JsonNode h) { if (Decide.ArgLong(h) == null) throw Bad("hwnd", "a whole number", h); }
        else { o.CheckFields("hwnd", "title", "title_contains", "process", "class", "pid"); o.Int("pid", 0); }
    }
    static void CheckFields(this JsonObject o, params string[] known)
    {
        o.CheckTexts();
        if (o.Select(f => f.Key).FirstOrDefault(k => !known.Contains(k)) is string bad)
            throw new ToolError("bad_args", "unknown selector field \"" + bad + "\"; known: " + string.Join(", ", known));
    }
    public static string BadText(this JsonObject o) => SelectorTexts.FirstOrDefault(k => o?[k] is JsonNode n && Decide.ArgText(n) == null);

    public static ToolError Bad(string k, string want, JsonNode got) => new("bad_args", k + " must be " + want + ", got " + Decide.ArgKind(got));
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
    public bool More, Pending, DepthCut, InDoc, NativeRows;
    public string Id, Err;
}

/// UIA3 core. Reading is always staged and bounded (never BuildUpdatedCache over the whole subtree),
/// operating via patterns or Win32 messages, then verifying the state.
static partial class Uia
{
    // Property-IDs (UIAutomationClient.h)
    const int P_Rid = 30000, P_Rect = 30001, P_Pid = 30002, P_Ctl = 30003, P_Name = 30005, P_Focus = 30008, P_Enabled = 30010,
        P_Aid = 30011, P_Cls = 30012, P_Pw = 30019, P_Hwnd = 30020, P_HasExpand = 30028, P_HasGrid = 30030,
        P_HasInvoke = 30031, P_HasRange = 30033, P_HasScrollItem = 30035, P_HasSelItem = 30036, P_HasToggle = 30041,
        P_HasValue = 30043, P_HasWindow = 30044, P_Value = 30045, P_GridRows = 30062, P_Expand = 30070, P_Selected = 30079,
        P_Toggle = 30086;
    const int PT_Invoke = 10000, PT_Value = 10002, PT_Range = 10003, PT_Expand = 10005, PT_Window = 10009, PT_SelItem = 10010,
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
    static IUIAutomationCacheRequest cr, crSearch, crSig, crSigNoVal, crLayout;
    static readonly Dictionary<IUIAutomationCacheRequest, IUIAutomationCacheRequest> kidsCache = new();
    static IUIAutomationTreeWalker walker, rawWalker;
    static object notSup;

    static IUIAutomationCacheRequest MakeCache(params int[] props)
    {
        var c = auto.CreateCacheRequest();
        foreach (var p in props) c.AddProperty(p);
        c.TreeScope = TreeScope.TreeScope_Element;
        c.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
        // Matching children-batched request for safe containers in Walk(): one ControlView COM call per container.
        var k = auto.CreateCacheRequest();
        foreach (var p in props) k.AddProperty(p);
        k.TreeScope = TreeScope.TreeScope_Element | TreeScope.TreeScope_Children;
        k.TreeFilter = auto.ControlViewCondition;
        k.AutomationElementMode = AutomationElementMode.AutomationElementMode_Full;
        kidsCache[c] = k;
        return c;
    }

    public static void Init()
    {
        auto = new CUIAutomation8();
        // Hard limit per COM call into a program (default would be 20 s): hanging providers do not block.
        ((IUIAutomation2)auto).TransactionTimeout = Config.UiaTransactionMs;
        ((IUIAutomation2)auto).ConnectionTimeout = Config.UiaConnectionMs;
        notSup = auto.ReservedNotSupportedValue;
        walker = auto.ControlViewWalker;
        rawWalker = auto.RawViewWalker;
        kidsCache.Clear();
        cr = MakeCache(P_Rid, P_Rect, P_Pid, P_Ctl, P_Name, P_Focus, P_Enabled, P_Aid, P_Cls, P_Pw, P_Hwnd,
            P_HasExpand, P_HasGrid, P_HasInvoke, P_HasRange, P_HasScrollItem, P_HasSelItem, P_HasToggle, P_HasValue,
            P_HasWindow, P_Value, P_GridRows, P_Expand, P_Selected, P_Toggle);
        // Lean cache requests avoid querying expensive properties (Value, Rect, pattern availability) during searches and signatures.
        crSearch = MakeCache(P_Rid, P_Ctl, P_Name, P_Aid, P_Cls, P_Hwnd);
        crSig = MakeCache(P_Rid, P_Ctl, P_Name, P_Cls, P_Hwnd, P_Toggle, P_Expand, P_Selected, P_Enabled, P_Pw, P_Value);
        crSigNoVal = MakeCache(P_Rid, P_Ctl, P_Name, P_Cls, P_Hwnd, P_Toggle, P_Expand, P_Selected, P_Enabled);
        crLayout = MakeCache(P_Rid, P_Ctl, P_Name, P_Rect);
    }

    // ------------------------------------------------------------ References (short IDs from read/find)

    static readonly object refGate = new();
    static readonly Dictionary<string, (IUIAutomationElement e, long hwnd)> refs = new();
    static int refCounter;

    static string NewRef(IUIAutomationElement e, long hwnd)
    {
        lock (refGate)
        {
            if (refs.Count > 20000)   // drop the older half, never the IDs of the running read
                foreach (var k in refs.Keys.OrderBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).Take(10000).ToList()) refs.Remove(k);
            var id = "e" + (++refCounter);
            refs[id] = (e, hwnd);
            return id;
        }
    }

    /// Identity of an element across reads. Runtime ID alone is not enough: a list view numbers its rows, so another row
    /// can get the same one; with role, name and automation ID an old ID never points at something else.
    static string RefKey(IUIAutomationElement e) =>
        RidKey(e) is string rid ? rid + "|" + Role(e) + "|" + S(e, P_Name) + "|" + S(e, P_Aid) : null;

    /// Removes all IDs of the window and returns them per element (oldest first, at most 20: every find and act hands out
    /// another ID for the same element), for reuse by the read that replaces them.
    static Dictionary<string, List<string>> TakeRefs(long hwnd)
    {
        var old = new Dictionary<string, List<string>>();
        lock (refGate)
            foreach (var k in refs.Where(kv => kv.Value.hwnd == hwnd).Select(kv => kv.Key).OrderBy(k => k.Length).ThenBy(k => k, StringComparer.Ordinal).ToList())
            {
                if (RefKey(refs[k].e) is string rk)
                {
                    if (!old.TryGetValue(rk, out var l)) old[rk] = l = new();
                    if (l.Count >= 20) l.RemoveAt(1);
                    l.Add(k);
                }
                refs.Remove(k);
            }
        return old;
    }

    static IUIAutomationElement FromRefRaw(string id, out long hwnd)
    {
        lock (refGate)
        {
            if (!refs.TryGetValue(id, out var r))
                throw new ToolError("stale_ref", "Reference " + id + " unknown (a new read/find of the window invalidates old IDs)");
            hwnd = r.hwnd;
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

    static IUIAutomationElement Cached(IUIAutomationElement e, IUIAutomationCacheRequest cache = null)
    {
        try { return e.BuildUpdatedCache(cache ?? cr); } catch (COMException ex) { throw Com(ex, "BuildUpdatedCache"); }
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
        if (Server.CooldownLeft(w.H) is var left && left > 0)
            throw new ToolError("window_cooldown", "Window just had a timeout and does not answer UIA yet; pause for at most " + left +
                " s more (ends as soon as it answers). read with native:true lists its Win32 controls without UIA",
                new JsonObject { ["retry_after_s"] = left });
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
        if (B(e, P_HasRange)) l.Add("rng");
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
        AppendStates(sb, e);
        if (B(e, P_HasGrid) && Get(e, P_GridRows) is int rows) sb.Append(" [rows=").Append(rows).Append(']');
        sb.Append(Pats(e));
        if (n.More) sb.Append(" [+more children]");
        if (n.Pending || n.DepthCut) sb.Append(" [not read]");
        if (n.Err != null) sb.Append(" [error ").Append(n.Err).Append(']');
        if (rects && Get(e, P_Rect) is double[] r && r.Length == 4)
            sb.Append(" @").Append((int)r[0]).Append(',').Append((int)r[1]).Append(',').Append((int)r[2]).Append(',').Append((int)r[3]);
        return sb.ToString();
    }

    static StringBuilder AppendStates(StringBuilder sb, IUIAutomationElement e, bool value = true)
    {
        foreach (var kv in States(e))
        {
            if (kv.Key == "value") { if (value) sb.Append(" =\"").Append(kv.Value.ToString().Replace("\n", " ")).Append('"'); }
            else if (kv.Key == "enabled") sb.Append(" (disabled)");
            else if (kv.Key == "selected") { if ((bool)kv.Value) sb.Append(" (selected)"); }
            else sb.Append(" (").Append(kv.Value).Append(')');
        }
        return B(e, P_Focus) ? sb.Append(" (focus)") : sb;
    }

    /// Natively read rows of a list view, printed under its node. Node: the row element that UI Automation shows as well (-1:
    /// none); its line carries the ID mark and the state, and it is printed only here.
    sealed record RowBlock(string Head, List<(int Node, string Line)> Rows, string More);

    // ------------------------------------------------------------ bounded traversal (breadth-first)

    /// The list is a Win32 list view that gives its texts natively: Read then prints all its rows natively, because each cell
    /// costs a proxy call of up to 20 ms through UI Automation. Not if one row takes longer than 0.5 s: UI Automation may have
    /// the cells sooner (measured: 640 slow cells in 1.5 s, 5 s for one row natively).
    static bool NativeList(IUIAutomationElement list, int kidMax)
    {
        var h = NativeHwnd(list);
        if (h == IntPtr.Zero || !Decide.IsListViewClass(Native.Class(h)) || !Native.TrySend(h, Native.LVM_GETITEMCOUNT, 0, 0, 1000, out var n)) return false;
        return (int)(long)n > kidMax
            || Native.ListViewRows(h, 0, 1, out _, budgetMs: 500, maxCols: ReadCols).Any(r => r.Any(c => !string.IsNullOrWhiteSpace(c)));
    }

    /// Columns of a natively read row in read.
    const int ReadCols = 32;

    /// Web content: fetch the children of page containers in one call (see Decide.BatchDocChildrenRole).
    static bool DocBatchDefault = true;

    /// Web containers that answered a batch with far more children than any walk shows (flat pages): walked child by
    /// child from then on, so the unbounded batch call is paid at most once per container.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> flatDocs = new();

    static List<Node> Walk(IUIAutomationElement root, int maxEl, int maxDepth, int maxKids, int offset, Deadline dl,
                           out string trunc, Func<IUIAutomationElement, bool> stopAt = null, Func<IUIAutomationElement, bool> noDescend = null,
                           IUIAutomationTreeWalker tw = null, Func<IUIAutomationElement, int> kidsOf = null,
                           IUIAutomationCacheRequest cache = null, bool? batchDoc = null, Func<IUIAutomationElement, bool> rowsNative = null)
    {
        tw ??= walker;
        var cReq = cache ?? cr;
        bool docBatch = batchDoc ?? DocBatchDefault;   // every walk (read, search, signature, menus) unless a caller says otherwise
        var nodes = new List<Node> { new() { E = root, Depth = 0, InDoc = Role(root) == "Document" } };
        var q = new Queue<int>();
        q.Enqueue(0);
        trunc = null;
        while (q.Count > 0)
        {
            int i = q.Dequeue();
            var n = nodes[i];
            if (n.Depth >= maxDepth) { n.DepthCut = true; continue; }
            if (i > 0 && noDescend != null && noDescend(n.E)) { n.Pending = true; continue; }
            var role = Role(n.E);
            if (i > 0 && tw != rawWalker && (Decide.IsLeafElement(role, S(n.E, P_Cls))
                || Decide.IsLeafInContext(role, Role(nodes[n.Parent].E), n.InDoc, I(n.E, P_Expand)))) continue;
            // a row of a list whose rows are all read natively: its cells add nothing
            if (i > 0 && nodes[n.Parent].NativeRows && role is "ListItem" or "DataItem") continue;
            if (rowsNative != null && rowsNative(n.E)) n.NativeRows = true;
            if (dl.Over) { trunc = "time"; n.Pending = true; break; }
            int k = 0, skip = i == 0 ? offset : 0, kidMax = kidsOf?.Invoke(n.E) ?? maxKids;
            bool childInDoc = n.InDoc || role == "Document";
            string flatKey = childInDoc && Decide.MayBeFlat(role) ? RidKey(n.E) : null;
            if (tw == walker && skip == 0 && (childInDoc ? docBatch && Decide.BatchDocChildrenRole(role) && !(flatKey != null && flatDocs.ContainsKey(flatKey))
                                                         : Decide.BatchChildrenRole(role))
                && kidsCache.TryGetValue(cReq, out var kReq))
            {
                IUIAutomationElementArray arr = null;
                IUIAutomationElement updated = null;
                bool got = false;
                try { updated = n.E.BuildUpdatedCache(kReq); arr = updated.GetCachedChildren(); got = true; }
                catch (COMException ex) { if (!childInDoc) { n.Err = "0x" + ((uint)ex.HResult).ToString("X8"); continue; } }
                finally { updated?.Dispose(); }
                // web content: a failed batch (timeout on a large container) falls back to walking child by child
                if (got) using (arr) {
                int len = arr?.Length ?? 0;
                if (flatKey != null && Decide.IsFlatBatch(len, kidMax)) flatDocs.TryAdd(flatKey, 0);
                for (int j = 0; j < len; j++)
                {
                    if (dl.Over) { trunc = "time"; break; }
                    if (nodes.Count >= maxEl) { trunc = "elements"; n.More = true; break; }
                    if (k >= kidMax) { n.More = true; break; }
                    var c = arr.GetElement(j);
                    nodes.Add(new Node { E = c, Depth = n.Depth + 1, Parent = i, InDoc = childInDoc });
                    n.Kids.Add(nodes.Count - 1);
                    q.Enqueue(nodes.Count - 1);
                    k++;
                    if (stopAt != null && stopAt(c)) { trunc = "found"; return nodes; }
                }
                if (trunc != null) break;
                continue;
                }
            }
            IUIAutomationElement c0;
            try { c0 = tw.GetFirstChildElementBuildCache(n.E, cReq); }
            catch (COMException ex) { n.Err = "0x" + ((uint)ex.HResult).ToString("X8"); continue; }
            var cur = c0;
            while (cur != null)
            {
                if (dl.Over) { trunc = "time"; break; }
                if (nodes.Count >= maxEl) { trunc = "elements"; n.More = true; break; }
                if (skip > 0) { skip--; }
                else
                {
                    if (k >= kidMax) { n.More = true; break; }
                    nodes.Add(new Node { E = cur, Depth = n.Depth + 1, Parent = i, InDoc = childInDoc });
                    n.Kids.Add(nodes.Count - 1);
                    q.Enqueue(nodes.Count - 1);
                    k++;
                    if (stopAt != null && stopAt(cur)) { trunc = "found"; return nodes; }
                }
                try { cur = tw.GetNextSiblingElementBuildCache(cur, cReq); }
                catch (COMException ex) { n.Err = "0x" + ((uint)ex.HResult).ToString("X8"); break; }
            }
            if (trunc != null) break;
        }
        foreach (var i in q) nodes[i].Pending = true;
        return nodes;
    }

    static IUIAutomationElement Root(Win w, IUIAutomationCacheRequest cache = null)
    {
        try { return auto.ElementFromHandleBuildCache(w.H, cache ?? cr); }
        catch (COMException ex) { throw Com(ex, "ElementFromHandle"); }
    }

    // ------------------------------------------------------------ Tool: read

    public static JsonObject Read(JsonObject a)
    {
        var visualMode = DecideVisual.ParseVisualMode(a.Str("visual"));
        if (visualMode == "invalid") throw new ToolError("bad_args", "visual: auto | always | never");
        int visualMaxDim = a.Int("max_dim", DecideVisual.DefaultVisualMaxDim);
        int visualQuality = a.Int("quality", DecideVisual.DefaultVisualQuality);
        var w = Wins.Resolve(a["window"]);
        int tmo = Math.Min(a.Int("timeout_ms", 4000), 20000);
        if (a.Bool("native", false)) return NativeRead(w, a.Int("max_elements", 400), new Deadline(tmo));
        if (PendingCall(w.Pid))
        {
            // UIA would only time out (and block the window for 60 s): give the Win32 view at once
            var nr = NativeRead(w, a.Int("max_elements", 400), new Deadline(tmo));
            nr["pending_call"] = true;
            nr["hint"] = "UIA to this program is blocked: an earlier act invoke has not returned (its click opened a modal dialog). " +
                         "Win32 view without UIA; act invoke on a button of that dialog by name works without UIA";
            if (visualMode == "always" || (visualMode == "auto" && (int)nr["elements"] == 0))
                Capture.AttachVisual(nr, (long)w.H, visualMaxDim, visualQuality, fallback: (int)nr["elements"] == 0, reason: (int)nr["elements"] == 0 ? "pending_call" : "requested");
            return nr;
        }
        Guard(w);
        if (a["collect"] != null) return Collect(w, a);
        int maxEl = a.Int("max_elements", 400), maxDepth = a.Int("max_depth", 30), maxKids = a.Int("max_children", 40);
        int offset = a.Int("offset", 0);
        var dl = new Deadline(tmo);
        IUIAutomationElement root;
        bool whole = a["within"] == null;
        bool web = whole && WebRoots(w, dl, cache: crSearch).Count > 0;   // Chromium: switch on web content accessibility first
        long tWeb = dl.Ms;
        if (whole)
        {
            try { root = Root(w); }
            catch (ToolError te) when (te.Code == "uia_timeout")
            {
                if (!web && NativeInstead(w, a, dl) is { } late)
                {
                    if (visualMode == "always") Capture.AttachVisual(late, (long)w.H, visualMaxDim, visualQuality, fallback: false, reason: "requested");
                    return late;
                }
                if (visualMode is "auto" or "always")
                {
                    var fb = new JsonObject
                    {
                        ["window"] = w.ToJson(), ["elements"] = 0, ["truncated"] = "time", ["uia_incomplete"] = true,
                        ["no_readable_controls"] = true, ["ms"] = dl.Ms,
                    };
                    Capture.AttachVisual(fb, (long)w.H, visualMaxDim, visualQuality, fallback: true, reason: "uia_timeout");
                    return fb;
                }
                throw;
            }
        }
        else root = One(w, a["within"], dl, out _, collectHints: true);
        long tRoot = dl.Ms;
        var nodes = Walk(root, maxEl, maxDepth, maxKids, offset, dl, out var trunc, tw: a.Str("view") == "raw" ? rawWalker : walker,
            // A dialog has its controls as direct children, easily more than 40 (the tab control of a property sheet comes
            // after the fields of the page and was missing without a word): the default limit is meant for lists.
            kidsOf: a["max_children"] != null ? null : e => Decide.DefaultKids(Role(e), I(e, P_Hwnd, 0) != 0, maxKids),
            batchDoc: a.Bool("_doc_batch", DocBatchDefault),
            // Win32 list view with more rows than UIA will show: all rows with all columns follow natively below the list,
            // so the cells of the UIA rows are not walked (each cell costs a slow proxy call: 4 s for 36 rows of a
            // service list, cut off by time, against about 1 s)
            rowsNative: a.Bool("cells", false) ? null : e => Role(e) == "List" && NativeList(e, maxKids));
        long tWalk = dl.Ms;
        if (whole && !a.Bool("_woken", false) && !nodes.Any(n => Role(n.E) == "Document") && WebEmpty(w) && WakeForWeb(w))
        {
            // the display was off: Chromium counts every window as occluded then and hides the page. Read once more,
            // before IDs or a snapshot of the empty tree are stored (since:"latest" compares with the caller's snapshot).
            var again = (JsonObject)a.DeepClone();
            again["_woken"] = true;
            var r2 = Read(again);
            r2["display_woken"] = true;
            return r2;
        }
        bool uiaOnlyRoot = whole && Decide.OnlyRootInTime(nodes.Count, trunc, nodes[0].Err);
        if (uiaOnlyRoot && !web && !WebEmpty(w) && NativeInstead(w, a, dl) is { } nat)
        {
            if (visualMode == "always") Capture.AttachVisual(nat, (long)w.H, visualMaxDim, visualQuality, fallback: false, reason: "requested");
            return nat;
        }
        bool compact = a.Bool("compact", false);
        int rawCount = nodes.Count;
        // Summarize full pre-compact tree for visual fallback detection (window chrome is excluded by DecideVisual).
        var treeSummary = whole ? new List<DecideVisual.TreeNodeSummary>(nodes.Count) : null;
        if (treeSummary != null)
            for (int i = 0; i < nodes.Count; i++)
            {
                var e = nodes[i].E;
                bool inter = B(e, P_HasInvoke) || B(e, P_HasToggle) || B(e, P_HasExpand) || B(e, P_HasSelItem) || B(e, P_HasValue) || B(e, P_HasRange);
                bool hasVal = B(e, P_HasValue) && (IsSecret(e) || S(e, P_Value) != "");
                treeSummary.Add(new DecideVisual.TreeNodeSummary(nodes[i].Parent, Role(e), S(e, P_Name), inter, hasVal));
            }
        // Pre-compute layout labels against the full sibling list before compact filtering drops sibling Text containers.
        var layoutLabels = new Dictionary<int, string>();
        for (int i = 0; i < nodes.Count; i++)
        {
            var ni = nodes[i];
            if (ni.Parent >= 0 && FieldRoles.Contains(Role(ni.E)) && Get(ni.E, P_Rect) is double[] fr && fr.Length == 4)
            {
                var lb = Decide.LabelFromLayout(fr, nodes[ni.Parent].Kids.Select(k => nodes[k]).Where(k => Role(k.E) == "Text").Select(k => (S(k.E, P_Name), Get(k.E, P_Rect) as double[])));
                if (Decide.LabelDiffers(lb, S(ni.E, P_Name))) layoutLabels[i] = lb;
            }
        }
        if (compact && nodes.Count > 1)
        {
            var kept = new bool[nodes.Count];
            var parents = new int[nodes.Count];
            for (int i = 0; i < nodes.Count; i++)
            {
                var e = nodes[i].E;
                parents[i] = nodes[i].Parent;
                bool inter = B(e, P_HasInvoke) || B(e, P_HasToggle) || B(e, P_HasExpand) || B(e, P_HasSelItem) || B(e, P_HasValue);
                bool hasVal = B(e, P_HasValue) && (IsSecret(e) || S(e, P_Value) != "");
                kept[i] = Decide.CompactKeep(Role(e), S(e, P_Name), i == 0, inter, hasVal);
            }
            var cDepths = Decide.CompactDepths(parents, kept);
            var map = new int[nodes.Count];
            var filtered = new List<Node>();
            var filteredLabels = new Dictionary<int, string>();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (!kept[i]) { map[i] = -1; continue; }
                int p = nodes[i].Parent;
                while (p >= 0 && !kept[p]) p = nodes[p].Parent;
                int np = p >= 0 ? map[p] : -1;
                var n = nodes[i];
                var nn = new Node { E = n.E, Depth = cDepths[i], Parent = np, More = n.More, Pending = n.Pending, DepthCut = n.DepthCut, Err = n.Err, NativeRows = n.NativeRows };
                int ni = filtered.Count;
                map[i] = ni;
                filtered.Add(nn);
                if (np >= 0) filtered[np].Kids.Add(ni);
                if (layoutLabels.TryGetValue(i, out var lb)) filteredLabels[ni] = lb;
            }
            nodes = filtered;
            layoutLabels = filteredLabels;
        }
        // IDs are assigned after the blocks are built: the block of a node (without its ID) is what snapshots compare
        long hw = (long)w.H;
        foreach (var n in nodes) n.Id = Decide.IdMark.ToString();
        bool rects = a.Bool("rects", false);
        int nativeRows = 0, rowsTotal = -1;
        // All native row reads of the call share the time that is left, at least 1.5 s. Without a limit a list with 20 000
        // rows ran into the time limit of the server, which then blocks the window.
        var rowTime = new Deadline((int)Math.Max(1500, tmo - dl.Ms));
        var blocks = new Dictionary<int, RowBlock>();
        var rowNodes = new HashSet<int>();   // row elements printed in the block of their list
        // All rows of a list view, not only max_children; returns their number, -1 = the list did not answer
        int readRows(int i, IntPtr lv, Func<int, string> head)
        {
            var n = nodes[i];
            int lim = Math.Max(maxKids, 500);
            var rows = Native.ListViewRows(lv, offset, lim, out int total, budgetMs: Math.Max(1, rowTime.Left), maxCols: ReadCols);
            if (total <= 0) return total;
            int cols = rows.Count > 0 && rows[0].Length == ReadCols ? Native.ListViewColumns(lv) : 0;
            rowsTotal = Math.Max(rowsTotal, total);
            var ind = new string(' ', (n.Depth + 1) * 2);
            int missing = total - offset - rows.Count;
            if (missing <= 0) n.More = false;   // nothing is missing, whatever UI Automation has shown
            var byRow = new Dictionary<int, int>();
            if (!rects)
                foreach (var k in n.Kids)
                    if (Decide.ListViewRowOf(S(nodes[k].E, P_Aid)) - offset is var r && r >= 0 && r < rows.Count && nodes[k].Kids.Count == 0 && nodes[k].Err == null
                        && (rows[r][0] ?? "").Trim() == S(nodes[k].E, P_Name).Trim() && byRow.TryAdd(r, k)) rowNodes.Add(k);
            blocks[i] = new RowBlock(
                ind + "[" + head(total) + (offset > 0 ? " from offset " + offset : "") + (cols > ReadCols ? ", first " + ReadCols + " of " + cols + " columns" : "") +
                    ", target via {role:ListItem,name}]\n",
                rows.Select((cells, r) =>
                {
                    var line = new StringBuilder(ind).Append("Row ").Append(offset + r);
                    if (!byRow.TryGetValue(r, out int k)) k = -1;
                    else AppendStates(line.Append(' ').Append(Decide.IdMark), nodes[k].E, value: false);
                    return (k, line.Append(": ").Append(string.Join(" | ", cells.Select(x => (x ?? "").Trim()))).Append('\n').ToString());
                }).ToList(),
                missing > 0 ? ind + "[+" + missing + " more, offset]\n" : "");
            if (rows.Count < Math.Min(total - offset, lim)) trunc ??= "time";
            nativeRows += rows.Count;
            return total;
        }
        // Output block of a node: the head (its line, with the ID mark) and the tail (native list rows under it)
        (string head, string tail) parts(int i)
        {
            var n = nodes[i];
            string tail = "";
            if (Role(n.E) == "List" && NativeHwnd(n.E) is var lh && lh != IntPtr.Zero && Decide.IsListViewClass(Native.Class(lh)))
            {
                int uiaRows = n.Kids.Count(k => Role(nodes[k].E) == "ListItem"), got = 0;
                if (uiaRows == 0) got = readRows(i, lh, total => "read natively: UIA exposes no rows, " + total + " rows");
                // UIA shows only part of the rows (max_children, offset): all rows natively, with the real number
                // (real case 04.12.2026: 38 of 113 rows, the rows wanted were missing without any notice)
                else if (n.NativeRows || Native.TrySend(lh, Native.LVM_GETITEMCOUNT, 0, 0, 1000, out var lcnt) && (int)(long)lcnt > uiaRows)
                    got = readRows(i, lh, total => total > uiaRows ? "UIA shows " + uiaRows + " of " + total + " rows; all rows read natively"
                                                                   : "all " + total + " rows read natively, cells:true reads the cells as elements");
                if (got < 0)
                {
                    tail = new string(' ', (n.Depth + 1) * 2) + "[rows and cells missing: the list did not answer natively (program busy or hung)]\n";
                    trunc ??= "time";
                }
            }
            var line = Line(n, rects);
            if (layoutLabels.TryGetValue(i, out var lb))
                line += " label=\"" + (lb.Length > 60 ? lb[..60] + "…" : lb) + "\"";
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
            return (line + "\n", tail);
        }
        var heads = new string[nodes.Count];
        var tails = new string[nodes.Count];
        for (int i = 0; i < nodes.Count; i++) (heads[i], tails[i]) = parts(i);
        // A row element is its line in the block; the content of the list itself are the rows without an element
        foreach (var (k, line) in blocks.Values.SelectMany(b => b.Rows)) if (k >= 0) heads[k] = line;
        var contents = new string[nodes.Count];
        for (int i = 0; i < nodes.Count; i++)
            contents[i] = heads[i] + (blocks.TryGetValue(i, out var b) ? b.Head + string.Concat(b.Rows.Where(r => r.Node < 0).Select(r => r.Line)) + b.More : tails[i]);
        var keys = Decide.NodeKeys(nodes.Select(n => (n.Parent, RidKey(n.E), Role(n.E), S(n.E, P_Name))).ToList());

        string sig = SnapSig(a), sinceReq = a.Str("since");
        SnapShot old = null;
        string sinceWhy = null;
        if (sinceReq != null) old = SnapFind(hw, sig, sinceReq, out sinceWhy);
        Decide.DiffResult diff = null;
        if (old != null)
        {
            // Same and changed nodes keep their ID (now pointing at the new element), new ones get new IDs, removed ones expire
            diff = Decide.DiffNodes(old.Nodes, keys.Select((k, i) => (k, contents[i])).ToList());
            for (int i = 0; i < nodes.Count; i++)
            {
                var en = diff.Entries[i];
                if (en.Kind == Decide.DiffKind.Added) nodes[i].Id = NewRef(nodes[i].E, hw);
                else { nodes[i].Id = en.OldId; SetRef(en.OldId, nodes[i].E, hw); }
            }
            foreach (var r in diff.Removed) DropRef(r.Id);
            if (whole) KeepRefs(hw, nodes.Select(n => n.Id).ToHashSet());   // like a full read: no other ID of the window stays valid
        }
        else
        {
            // An element that is still there unchanged (same runtime ID, role, name, automation ID) keeps the ID of earlier
            // reads: a caller may hold several IDs and read in between (a switch was not switched back: stale_ref).
            var kept = whole ? TakeRefs(hw) : new();
            foreach (var n in nodes)
            {
                if (RefKey(n.E) is string rk && kept.Remove(rk, out var ids)) { n.Id = ids[0]; foreach (var id in ids) SetRef(id, n.E, hw); }
                else n.Id = NewRef(n.E, hw);
            }
        }
        var snap = SnapStore(hw, sig, nodes.Select((n, i) => (keys[i], n.Id, contents[i])).ToList());
        var sb = new StringBuilder();
        void emit(int i)
        {
            sb.Append(Decide.WithId(heads[i], nodes[i].Id));
            foreach (var k in nodes[i].Kids) if (!rowNodes.Contains(k)) emit(k);
            if (!blocks.TryGetValue(i, out var b)) { sb.Append(tails[i]); return; }
            sb.Append(b.Head);
            foreach (var (k, line) in b.Rows) sb.Append(k < 0 ? line : Decide.WithId(line, nodes[k].Id));
            sb.Append(b.More);
        }
        var res = new JsonObject
        {
            ["window"] = w.ToJson(), ["elements"] = nodes.Count, ["truncated"] = trunc ?? (nodes.Any(n => n.More) ? "children" : null), ["ms"] = dl.Ms, ["snapshot"] = snap.Id,
        };
        if (compact) { res["compact"] = true; res["elements_raw"] = rawCount; }
        bool autoFull = false;
        if (diff != null && a.Bool("_auto_full", false))
        {
            int add0 = diff.Entries.Count(e => e.Kind == Decide.DiffKind.Added);
            int chg0 = diff.Entries.Count(e => e.Kind == Decide.DiffKind.Changed);
            autoFull = Decide.AfterReadFullTree("auto", true, nodes.Count, add0, chg0);
        }
        if (diff == null || autoFull)
        {
            emit(0);
            res["tree"] = sb.ToString();
            if (autoFull) { res["since"] = old.Id; res["auto_full"] = true; }
        }
        else
        {
            int added = 0, changed = 0;
            void walkDiff(int i)
            {
                var k = diff.Entries[i].Kind;
                if (k != Decide.DiffKind.Same)
                {
                    sb.Append(k == Decide.DiffKind.Added ? "+ " : "~ ").Append(Decide.WithId(contents[i], nodes[i].Id));
                    if (k == Decide.DiffKind.Added) added++; else changed++;
                }
                foreach (var c in nodes[i].Kids) walkDiff(c);
            }
            walkDiff(0);
            foreach (var r in diff.Removed) sb.Append("- ").Append(Decide.WithId(r.Content, r.Id));
            res["since"] = old.Id;
            res["changes"] = new JsonObject { ["added"] = added, ["changed"] = changed, ["removed"] = diff.Removed.Count };
            res["diff"] = added + changed + diff.Removed.Count == 0 ? "no change since " + old.Id : sb.ToString();
        }
        if (nativeRows > 0) res["native_rows"] = nativeRows;
        if (rowsTotal >= 0) res["rows_total"] = rowsTotal;
        res["t"] = new JsonObject { ["web_roots"] = tWeb, ["root"] = tRoot - tWeb, ["walk"] = tWalk - tRoot, ["render"] = dl.Ms - tWalk };
        var hints = new List<string>();
        bool webContentNone = whole && !nodes.Any(n => Role(n.E) == "Document") && WebEmpty(w);
        bool minimizedEmpty = whole && nodes.Count <= 1 && Native.IsIconic(w.H);
        string visualReason = null;
        bool noReadable = whole && !minimizedEmpty
            && DecideVisual.HasNoReadableControls(treeSummary, webContentNone, uiaOnlyRoot, nativeRows, out visualReason);
        if (noReadable) res["no_readable_controls"] = true;
        if (webContentNone)
        {
            res["web_content"] = "none";
            hints.Add(WebEmptyHint);
        }
        else if (minimizedEmpty)
        {
            res["minimized"] = true;
            hints.Add(MinimizedHint);
        }
        if (visualMode == "always" || (visualMode == "auto" && noReadable))
        {
            Capture.AttachVisual(res, (long)w.H, visualMaxDim, visualQuality, fallback: noReadable, reason: noReadable ? visualReason : "requested");
        }
        else if (noReadable && !webContentNone)
        {
            hints.Add("No readable UI controls exposed; retry read with visual:\"auto\" (or screenshot) and use act with x/y or keys");
        }
        if (trunc != null || nodes.Any(n => n.More))
            hints.Add("Read was truncated. Target a subtree: read {within:\"<id>\"}; page through long lists with offset; " +
                             "limits: max_elements, max_children, max_depth, timeout_ms" +
                             (web ? "; browser window: the page alone with read {within:{role:\"Document\",index:0}}" : "") +
                             (diff != null ? "; a truncated read can show elements as added/removed that were only cut off" : ""));
        if (sinceWhy != null) hints.Add("since ignored, full read: " + sinceWhy);
        if (hints.Count > 0) res["hint"] = string.Join(". ", hints);
        if (a.Str("format") == "json")
        {
            bool jsonDiff = diff != null && !autoFull;
            var arr = new JsonArray();
            for (int i = 0; i < nodes.Count; i++)
            {
                if (jsonDiff && diff.Entries[i].Kind == Decide.DiffKind.Same) continue;
                var n = nodes[i];
                var d = Describe(n.E, n.Id);
                d["depth"] = n.Depth;
                if (jsonDiff) d["change"] = diff.Entries[i].Kind == Decide.DiffKind.Added ? "added" : "changed";
                if (Get(n.E, P_Rect) is double[] r && r.Length == 4) d["rect"] = new JsonArray((int)r[0], (int)r[1], (int)r[2], (int)r[3]);
                arr.Add(d);
            }
            res["list"] = arr;
            if (jsonDiff) res["removed"] = new JsonArray(diff.Removed.Select(r => (JsonNode)r.Id).ToArray());
        }
        return res;
    }

    /// The Win32 view of a window whose UI Automation did not answer in time (real case 22.12.2026: confirmation dialog of
    /// an installer, 6 s for the window alone, its two buttons missing). Null: the window has no Win32 controls to show.
    static JsonObject NativeInstead(Win w, JsonObject a, Deadline dl)
    {
        // the time of the call is used up already: 0.8 s more, at most 0.5 s for a text
        var nr = NativeRead(w, a.Int("max_elements", 400), new Deadline(800), 500);
        if ((int)nr["elements"] == 0) return null;
        nr["truncated"] = "time";
        nr["uia_incomplete"] = true;
        nr["ms"] = dl.Ms;
        nr["hint"] = "UI Automation of this window did not answer in time, so this is the " + ((string)nr["hint"]) +
                     ". A longer timeout_ms may give the UIA tree";
        return nr;
    }

    /// Win32 child windows of a window without any UIA call: class, control ID, text, state, combo box entries.
    /// For dialogs whose UIA provider hangs (real case 26.11.2026: WinForms dialog, uia_timeout five times in a row,
    /// only screenshot and close worked). Texts of password fields are not read.
    static JsonObject NativeRead(Win w, int max, Deadline dl, uint textMs = 2000)
    {
        var sb = new StringBuilder();
        // A busy program answers no message, and every control would cost the full wait: after the first late answer only
        // the captions Windows keeps itself (buttons, labels; not the content of edit fields).
        bool busy = false;
        string text(IntPtr h)
        {
            busy |= dl.Over;
            if (!busy && Native.TryGetText(h, 300, (uint)Math.Clamp(dl.Left, 1, textMs)) is string t) return t;
            busy |= Native.IsWindow(h);   // no answer although the control is still there
            return Native.Text(h);
        }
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
            var txt = pw ? "***" : text(h);
            Native.GetWindowRect(h, out var r);
            sb.Append(' ', depth * 2).Append(cls).Append(" #").Append(id);
            if (txt != "") sb.Append(" \"").Append(txt.Replace("\r", " ").Replace("\n", " ")).Append('"');
            if (!Native.IsWindowEnabled(h)) sb.Append(" (disabled)");
            sb.Append(" @").Append(r.Left).Append(',').Append(r.Top).Append(',').Append(r.Right - r.Left).Append(',').Append(r.Bottom - r.Top);
            if (!busy && cls.Contains("COMBOBOX", StringComparison.OrdinalIgnoreCase))
            {
                int cn = Native.ComboCount(h);
                if (cn > 0) sb.Append(" items=").Append(cn).Append(": ").Append(string.Join(" | ", Enumerable.Range(0, Math.Min(cn, 50)).Select(i => Native.ComboItem(h, i) ?? "?")));
            }
            sb.Append('\n');
        }
        var res = new JsonObject
        {
            ["window"] = w.ToJson(), ["elements"] = n, ["native"] = true, ["tree"] = sb.ToString(),
            ["hint"] = "Win32 view without UIA (class #control-ID \"text\" @screen rect). act invoke on a push button by name or " +
                       "aid (control ID) works without UIA when UIA is blocked; other actions need UIA; close works without it",
        };
        if (busy)
        {
            res["busy"] = true;
            res["hint"] = (string)res["hint"] + ". The program was busy: texts of edit fields and entries of combo boxes can be missing";
        }
        return res;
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

    static bool IsRefSelector(JsonNode sel) =>
        sel is JsonValue || J.RefOf(sel) != null;

    static List<(IUIAutomationElement e, int depth)> Win32ByAid(Win w, IntPtr scopeHwnd, JsonObject s, int need)
    {
        if (scopeHwnd == IntPtr.Zero || !Decide.AllowsWin32AidFastPath(w.Cls)) return null;
        if (!Decide.TryParseWin32ControlId(s.Str("aid"), out int ctlId)) return null;
        var hwnds = Native.ChildrenWithCtrlId(scopeHwnd, ctlId);
        if (hwnds.Count == 0) return null;
        var hits = new List<(IUIAutomationElement e, int depth)>();
        var seen = new HashSet<string>();
        foreach (var ch in hwnds)
        {
            IUIAutomationElement el;
            try { el = auto.ElementFromHandleBuildCache(ch, crSearch); }
            catch (COMException) { continue; }
            if (Match(el, s) && (RidKey(el) is not string k || seen.Add(k)))
            {
                hits.Add((el, 0));
                if (hits.Count >= need) break;
            }
        }
        return hits.Count > 0 ? hits : null;
    }

    static bool SkipInStage1(IUIAutomationElement e, string targetRole)
    {
        var r = Role(e);
        if (ListRoles.Contains(r)) return true;
        return r == "ScrollBar" && !string.Equals(targetRole, "ScrollBar", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(targetRole, "Thumb", StringComparison.OrdinalIgnoreCase);
    }

    /// Selector: "e12" (ID from read/find) or {id} or {name|name_contains|aid|role|class, index, within}.
    /// Stage 1 does not descend into lists/tables (event list with thousands of rows); stage 2 only runs if stage 1 found nothing
    /// or the requested role is a list-only role (ListItem, DataItem, HeaderItem).
    /// Note: elements returned by Search (other than ref lookups) carry crSearch properties; callers that need full
    /// properties call Cached() on the few matched elements.
    static List<(IUIAutomationElement e, int depth)> Search(Win w, JsonNode sel, Deadline dl, int need, out string trunc, List<IUIAutomationElement> nearPool = null)
    {
        trunc = null;
        if (J.RefOf(sel) is string rid) return new() { (FromRefChecked(rid), 0) };
        var s = sel as JsonObject ?? throw new ToolError("bad_args", "Selector must be \"e12\" or an object");
        if (s.Count == 0 || (s.Count == 1 && s["index"] != null)) throw new ToolError("bad_args", "empty selector");
        s.CheckElement();
        IUIAutomationElement root = null;
        if (s["within"] != null)
        {
            root = Scope(w, s["within"], dl);
            if (Win32ByAid(w, NativeHwnd(root), s, need) is { } aidInScope) return aidInScope;
        }
        else if (Win32ByAid(w, w.H, s, need) is { } aidHits)
        {
            return aidHits;
        }
        root ??= Root(w, crSearch);
        var reqRole = s.Str("role");
        bool rowTarget = Decide.DirectListSearchRole(reqRole);
        if (s["within"] != null && NativeListRows(root, s, dl, need) is { } rowsFound) return rowsFound;
        if (s["within"] == null && reqRole is string rl0 && (string.Equals(rl0, "ListItem", StringComparison.OrdinalIgnoreCase) || string.Equals(rl0, "DataItem", StringComparison.OrdinalIgnoreCase)))
        {
            // Row of a Win32 list view without within: the row texts natively first. The UIA walk through a list with
            // 113 rows ran out of time with 0 matches although the row existed (real case 04.12.2026).
            var hits = new List<(IUIAutomationElement e, int depth)>();
            foreach (var lv in Native.ChildrenOfClass(w.H, Decide.IsListViewClass).Where(Native.IsWindowVisible).Take(8))
            {
                IUIAutomationElement le;
                try { le = auto.ElementFromHandleBuildCache(lv, crSearch); } catch { continue; }
                if (NativeListRows(le, s, dl, need) is { } r) hits.AddRange(r);
                if (hits.Count >= need) break;
            }
            if (hits.Count > 0) return hits;
        }
        var found = new List<(IUIAutomationElement, int)>();
        var seen = new HashSet<string>();
        bool collectNear = nearPool != null && !rowTarget && s.Str("aid") == null && (s.Str("name") != null || s.Str("name_contains") != null);
        bool collecting = false;
        Func<IUIAutomationElement, bool> stop = e =>
        {
            if (Match(e, s) && (RidKey(e) is not string k || seen.Add(k))) found.Add((e, 0));
            else if (collecting && found.Count == 0 && nearPool.Count < 1500) nearPool.Add(e);
            return found.Count >= need;
        };
        // Chromium: web content first (see WebRoots), then the whole window without descending into the web roots again
        var web = s["within"] == null ? WebRoots(w, dl, cache: crSearch) : new();
        var webH = web.Select(x => (long)NativeHwnd(x)).Where(x => x != 0).ToHashSet();
        string t = null, tr = null;
        void pass(Func<IUIAutomationElement, bool> nd, bool collect = false)
        {
            collecting = collect;
            foreach (var wr in web)
            {
                if (found.Count >= need || dl.Over || stop(wr)) return;
                Walk(wr, s.Int("max_elements", 3000), 40, s.Int("max_children", 400), 0, dl, out t, stop, nd, cache: crSearch);
                if (t != null && t != "found") tr = t;
            }
            if (found.Count >= need || dl.Over) return;
            var walked = Walk(root, s.Int("max_elements", 3000), 40, s.Int("max_children", 400), 0, dl, out t, stop,
                 e => (nd != null && nd(e)) || (webH.Count > 0 && webH.Contains((long)I(e, P_Hwnd, 0))), cache: crSearch);
            // If the root itself timed out on its first child query (dead UIA provider, e.g. orphaned modal dialog),
            // surface uia_timeout immediately so act invoke can fall back to NativeInvoke without retrying until timeout_ms.
            if (found.Count == 0 && web.Count == 0 && walked.Count == 1 && walked[0].Err == "0x80131505")
                throw new ToolError("uia_timeout", "Walk: 0x80131505 root children timed out (read with native:true lists the Win32 controls without UIA)");
            tr = t == "found" ? null : t ?? tr;
        }
        if (!rowTarget) pass(e => SkipInStage1(e, reqRole), collect: collectNear);
        if (found.Count == 0 && !dl.Over) pass(null, collect: false);
        trunc = tr;
        if (s["within"] == null && Match(root, s) && !found.Any(f => auto.CompareElements(f.Item1, root) != 0)) found.Insert(0, (root, 0));
        return found;
    }

    static bool CanBatchSearch(JsonNode sel) =>
        sel is JsonObject s && s.Count > 0 && !(s.Count == 1 && s["index"] != null) && s.BadText() == null
        && J.RefOf(s) == null && s["within"] == null
        && s["max_elements"] == null && s["max_children"] == null
        && !Decide.DirectListSearchRole(s.Str("role"));

    /// Searches multiple top-level selectors in one bounded UIA walk (using crSearch), avoiding N separate tree traversals
    /// in verify and wait.any. Numeric Win32 aids are resolved in one EnumChildWindows pass first; stage 1 skips lists/tables
    /// and scrollbars; stage 2 runs only for still-unmatched queries (and is skipped when stopOnAny already has a match).
    static Dictionary<string, (List<(IUIAutomationElement e, int depth)> found, string trunc)> MultiSearch(
        Win w, List<(string key, JsonObject sel, int need)> queries, Deadline dl, bool stopOnAny = false)
    {
        var res = new Dictionary<string, (List<(IUIAutomationElement e, int depth)> found, string trunc)>();
        var found = new List<(IUIAutomationElement e, int depth)>[queries.Count];
        var seen = new HashSet<string>[queries.Count];
        var aidResolved = new bool[queries.Count];
        for (int i = 0; i < queries.Count; i++) { found[i] = new(); seen[i] = new(); }
        bool anyMatched = false;

        // Fast bulk pass for numeric Win32 control IDs (one EnumChildWindows call instead of walking UIA).
        if (Decide.AllowsWin32AidFastPath(w.Cls))
        {
            var wantIds = new HashSet<int>();
            var qCid = new int[queries.Count];
            for (int i = 0; i < queries.Count; i++)
                if (Decide.TryParseWin32ControlId(queries[i].sel.Str("aid"), out int cid)) { qCid[i] = cid; wantIds.Add(cid); }
            if (wantIds.Count > 0)
            {
                var byId = Native.ChildrenByCtrlIds(w.H, wantIds);
                var elemCache = new Dictionary<IntPtr, IUIAutomationElement>();
                for (int i = 0; i < queries.Count; i++)
                {
                    if (qCid[i] <= 0 || !byId.TryGetValue(qCid[i], out var hwnds)) continue;
                    foreach (var ch in hwnds)
                    {
                        if (!elemCache.TryGetValue(ch, out var el))
                        {
                            try { el = auto.ElementFromHandleBuildCache(ch, crSearch); }
                            catch (COMException) { el = null; }
                            elemCache[ch] = el;
                        }
                        if (el == null || !Match(el, queries[i].sel)) continue;
                        if (RidKey(el) is string k && !seen[i].Add(k)) continue;
                        found[i].Add((el, 0));
                        if (found[i].Count >= queries[i].need) break;
                    }
                    if (found[i].Count > 0)
                    {
                        aidResolved[i] = true;
                        if (found[i].Count >= queries[i].need) anyMatched = true;
                        if (stopOnAny && anyMatched) break;
                    }
                }
            }
        }

        var remaining = (stopOnAny && anyMatched)
            ? new List<int>()
            : Enumerable.Range(0, queries.Count).Where(i => !aidResolved[i]).ToList();
        IUIAutomationElement root = null;
        string tr1 = null, tr2 = null;
        bool ranPass2 = false;
        HashSet<int> missedSet = new();

        if (remaining.Count > 0 && !dl.Over)
        {
            root = Root(w, crSearch);
            var web = WebRoots(w, dl, cache: crSearch);
            var webH = web.Select(x => (long)NativeHwnd(x)).Where(x => x != 0).ToHashSet();
            bool anyScrollTarget = remaining.Any(i => queries[i].sel.Str("role") is string r &&
                (string.Equals(r, "ScrollBar", StringComparison.OrdinalIgnoreCase) || string.Equals(r, "Thumb", StringComparison.OrdinalIgnoreCase)));

            string runPass(Func<IUIAutomationElement, bool> nd, List<int> active)
            {
                if (active.Count == 0 || dl.Over) return null;
                int done = 0;
                Func<IUIAutomationElement, bool> stop = e =>
                {
                    string rid = null;
                    bool ridRead = false;
                    foreach (var qi in active)
                    {
                        if (found[qi].Count >= queries[qi].need) continue;
                        if (!Match(e, queries[qi].sel)) continue;
                        if (!ridRead) { rid = RidKey(e); ridRead = true; }
                        if (rid != null && !seen[qi].Add(rid)) continue;
                        found[qi].Add((e, 0));
                        if (found[qi].Count >= queries[qi].need)
                        {
                            done++;
                            anyMatched = true;
                            if (stopOnAny) return true;
                        }
                    }
                    return done >= active.Count;
                };
                string t = null, tr = null;
                foreach (var wr in web)
                {
                    if (done >= active.Count || (stopOnAny && anyMatched) || dl.Over || stop(wr)) break;
                    Walk(wr, 3000, 40, 400, 0, dl, out t, stop, nd, cache: crSearch);
                    if (t != null && t != "found") tr = t;
                }
                if (done < active.Count && !(stopOnAny && anyMatched) && !dl.Over)
                {
                    Walk(root, 3000, 40, 400, 0, dl, out t, stop,
                         e => (nd != null && nd(e)) || (webH.Count > 0 && webH.Contains((long)I(e, P_Hwnd, 0))), cache: crSearch);
                    tr = t == "found" ? null : t ?? tr;
                }
                return tr;
            }

            tr1 = runPass(e => ListRoles.Contains(Role(e)) || (!anyScrollTarget && Role(e) == "ScrollBar"), remaining);
            var missed = remaining.Where(i => found[i].Count == 0).ToList();
            ranPass2 = missed.Count > 0 && !dl.Over && !(stopOnAny && anyMatched);
            tr2 = ranPass2 ? runPass(null, missed) : null;
            missedSet = missed.ToHashSet();
        }

        for (int i = 0; i < queries.Count; i++)
        {
            if (!aidResolved[i] && root != null && Match(root, queries[i].sel) && !found[i].Any(f => auto.CompareElements(f.e, root) != 0))
                found[i].Insert(0, (root, 0));
            string tr = aidResolved[i] || found[i].Count >= queries[i].need ? null : (missedSet.Contains(i) ? (ranPass2 ? tr2 : tr1) : tr1);
            res[queries[i].key] = (found[i], tr);
        }
        return res;
    }

    // ------------------------------------------------------------ Chromium web content (Edge, Chrome, Electron)

    static readonly HashSet<IntPtr> webWarm = new();

    /// UIA roots of the visible web pages of a Chromium window (one per Chrome_RenderWidgetHostHWND).
    /// Chromium switches on accessibility for web content only on the first UIA access to the renderer window and fills
    /// the tree asynchronously; until then the page has no children. Measured (Windows 11, Edge, certificate warning
    /// page): the first find saw only the browser UI, the second one also the page buttons. Therefore wait
    /// once per renderer window (at most waitMs) until the page has children. The web roots are searched first: breadth-first
    /// search through the browser UI (tabs, toolbar, favourites) ran out of time in a slow VM before it reached the page.
    static List<IUIAutomationElement> WebRoots(Win w, Deadline dl, int waitMs = 3000, IUIAutomationCacheRequest cache = null)
    {
        var l = new List<IUIAutomationElement>();
        if (w.Cls != "Chrome_WidgetWin_1") return l;
        var cReq = cache ?? cr;
        foreach (var h in Native.ChildrenOfClass(w.H, "Chrome_RenderWidgetHostHWND"))
        {
            IUIAutomationElement r;
            try { r = auto.ElementFromHandleBuildCache(h, cReq); } catch { continue; }
            bool warm;
            lock (webWarm) warm = webWarm.Contains(h);
            if (!warm)
            {
                var wait = new Deadline(waitMs);
                bool done = false;
                while (!dl.Over && !wait.Over)
                {
                    try { using var first = walker.GetFirstChildElement(r); if (first != null) { done = true; break; } } catch { done = true; break; }
                    Thread.Sleep(Decide.FastPollMs(wait.Ms));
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
        var raw = FromRefRaw(id, out _);
        IUIAutomationElement e;
        try { e = raw.BuildUpdatedCache(cr); }
        catch (COMException ex) when ((uint)ex.HResult == 0x80131505) { throw Com(ex, "BuildUpdatedCache"); }
        catch (COMException) { throw new ToolError("stale_ref", "Element " + id + " no longer exists"); }
        int epid = I(e, P_Pid, 0);
        if (!Config.AllowedPid(epid, Native.ProcName(epid)))
            throw new ToolError("not_allowed", "Element belongs to a process outside the allowlist");
        return e;
    }

    /// The last One() took a single match from a search that was cut off: a second match may exist behind the limit.
    [ThreadStatic] static bool LastOneUnconfirmed;
    /// Screen rectangle [x, y, w, h] of the element the last One() returned (the action recorder frames it).
    [ThreadStatic] internal static double[] LastTargetRect;

    /// Targets the running batch has resolved (key: window handle and selector). Only set while a batch runs, see Batch.
    [ThreadStatic] static Dictionary<string, IUIAutomationElement> batchTargets;

    /// Key of a selector whose unique match a batch may reuse while nothing changed (see Decide.BatchKeepsTargets); null
    /// outside a batch and for selectors that depend on their surroundings (index, within, ref, list rows, own limits).
    static string TargetKey(Win w, JsonNode sel) =>
        batchTargets != null && sel is JsonObject s && s["index"] == null && CanBatchSearch(sel) ? (long)w.H + "|" + s.ToJsonString() : null;

    /// The element an earlier step of the batch found for this selector, if it still matches, has a rectangle and is
    /// still attached. If the control itself or one of its three nearest ancestors has a native window, that window
    /// must be visible inside this top-level window: a control on a hidden wizard or tab page keeps answering UIA, but
    /// a search would not find it any more and it must not be reused. Elements without a native window that close (web
    /// content, WPF) are taken on match, rectangle and parent alone. Two to five calls instead of a walk over the
    /// whole window. Otherwise forgotten: the normal search runs.
    static IUIAutomationElement BatchTarget(Win w, string key, JsonObject s)
    {
        if (key == null || !batchTargets.TryGetValue(key, out var raw)) return null;
        try
        {
            var el = raw.BuildUpdatedCache(cr);
            if (Match(el, s) && Get(el, P_Rect) is double[] r && r.Length == 4 && r[2] > 0 && r[3] > 0)
            {
                var cur = el;
                var h = NativeHwnd(cur);
                bool attached = true;
                for (int i = 0; i < 3 && h == IntPtr.Zero && attached; i++)
                {
                    cur = walker.GetParentElementBuildCache(cur, crSearch);
                    if (cur == null) attached = false; else h = NativeHwnd(cur);
                }
                if (attached && (h == IntPtr.Zero || (Native.IsWindowVisible(h) && (h == w.H || Native.GetAncestor(h, 2 /* GA_ROOT */) == w.H))))
                    return el;
            }
        }
        catch (Exception) { }   // the COM layer maps some results to other exception types: any failure means search again
        batchTargets.Remove(key);
        return null;
    }

    static IUIAutomationElement One(Win w, JsonNode sel, Deadline dl, out string id, bool collectHints = false)
    {
        bool isRef = IsRefSelector(sel);
        int index = (sel as JsonObject)?.Int("index", -1) ?? -1;
        var nearPool = collectHints && !isRef && index < 0 ? new List<IUIAutomationElement>() : null;
        string tkey = TargetKey(w, sel);
        if (BatchTarget(w, tkey, sel as JsonObject) is { } known)
        {
            LastOneUnconfirmed = false;
            id = NewRef(known, (long)w.H); LastTargetRect = Get(known, P_Rect) as double[]; return known;
        }
        var found = Search(w, sel, dl, index >= 0 ? index + 1 : 2, out var trunc, nearPool);
        LastOneUnconfirmed = index < 0 && found.Count == 1 && trunc != null;
        if (index >= 0)
        {
            if (found.Count > index)
            {
                var el = isRef ? found[index].e : Cached(found[index].e);
                id = NewRef(el, (long)w.H); LastTargetRect = Get(el, P_Rect) as double[]; return el;
            }
        }
        else if (found.Count == 1)
        {
            var el = isRef ? found[0].e : Cached(found[0].e);
            if (tkey != null && trunc == null) batchTargets[tkey] = el;
            id = NewRef(el, (long)w.H); LastTargetRect = Get(el, P_Rect) as double[]; return el;
        }
        else if (found.Count > 1)
        {
            // The title bar's own buttons (Close, Minimize ...) share names with client buttons: if exactly one match is
            // outside a TitleBar element, take it (search a few more matches first; Search stops at 2 otherwise).
            var all = found;
            try { all = Search(w, sel, dl, 8, out _); } catch (ToolError) { }
            if (all.Count < found.Count) all = found;
            var tb = all.Select(f => InTitleBar(f.e)).ToList();
            int pick = Decide.PreferOutsideTitleBar(tb);
            if (pick >= 0)
            {
                var el = Cached(all[pick].e);
                id = NewRef(el, (long)w.H); LastTargetRect = Get(el, P_Rect) as double[]; return el;
            }
            var c = new JsonArray();
            for (int i = 0; i < all.Count; i++)
            {
                var ce = Cached(all[i].e);
                var d = Describe(ce, NewRef(ce, (long)w.H));
                if (tb[i]) d["in_title_bar"] = true;
                c.Add(d);
            }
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
                if (lv != IntPtr.Zero && Decide.IsListViewClass(Native.Class(lv))) extra["list"] = ListState(lv);
            }
            catch { }
        }
        // Win32 tab pages: the field may be on another tab (real case 26.11.2026: after a tab change a field of the
        // previous tab was searched four times)
        if (ActiveTabs(w) is JsonArray at) extra["active_tab"] = at;
        bool minimized = Native.IsIconic(w.H);
        if (minimized) { extra["minimized"] = true; extra["hint"] = MinimizedHint; }
        else if (found.Count == 0 && index < 0 && nearPool != null) AttachNearHints(extra, w, sel, nearPool);
        throw new ToolError("not_found", (sel is JsonObject s2 && s2["within"] != null ? "Element not found in the within scope" : "Element not found") +
            (trunc != null ? " (search truncated: " + trunc + ")" : ""), extra);
    }

    /// Names of the selected tabs of the visible Win32 tab controls of a window (null: none). Only tabs of pages that are
    /// shown; one UIA call per tab control.
    static JsonArray ActiveTabs(Win w)
    {
        try
        {
            var l = new JsonArray();
            foreach (var t in Native.Descendants(w.H).Where(h => Native.Class(h) == "SysTabControl32" && Native.IsWindowVisible(h)).Take(4))
            {
                using var te = auto.ElementFromHandleBuildCache(t, cr);
                using var cond = auto.CreatePropertyCondition(P_Selected, true);
                using var sel = te.FindFirstBuildCache(TreeScope.TreeScope_Children, cond, cr);
                if (sel != null) l.Add((JsonNode)S(sel, P_Name));
            }
            return l.Count > 0 ? l : null;
        }
        catch { return null; }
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
            foreach (var f in found) { var ce = Cached(f.e); c.Add(Describe(ce, NewRef(ce, (long)w.H))); }
            throw new ToolError("ambiguous_within", "within matches several elements: make it unique (index, role, class, or an ID from read/find)",
                new JsonObject { ["within"] = within.DeepClone(), ["candidates"] = c });
        }
        if (sr.Error == "unconfirmed")
        {
            // One match, but the search stopped before it could rule out a second one: do not act on it. The caller's
            // retry (act/menu) gives the next attempt all remaining time.
            var ce0 = Cached(found[0].e);
            throw new ToolError("not_found", "within scope not confirmed unique (search truncated: " + trunc + "); nothing was executed. " +
                "Make within more specific (role, class, index) or raise timeout_ms",
                new JsonObject { ["missing"] = "within", ["within"] = within.DeepClone(), ["truncated"] = trunc, ["unconfirmed"] = true,
                                 ["candidates"] = new JsonArray(Describe(ce0, NewRef(ce0, (long)w.H))) });
        }
        if (sr.Error != null)
        {
            var sex = new JsonObject { ["missing"] = "within", ["within"] = within.DeepClone(), ["truncated"] = trunc };
            if (Native.IsIconic(w.H)) { sex["minimized"] = true; sex["hint"] = MinimizedHint; }
            throw new ToolError("not_found", "within scope not found" + (trunc != null ? " (search truncated: " + trunc + ")" : ""), sex);
        }
        var pick = found[sr.Pick].e;
        bool unconfirmed = sr.Unconfirmed;
        var res = (IsRefSelector(within) ? pick : Cached(pick), unconfirmed);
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
        string nm = s.Str("name"), nc = s.Str("name_contains");
        if (!Decide.NativeRowSelector(s.Str("role"), nm, nc, s.Str("aid") != null || s.Str("class") != null)) return null;
        var lv = NativeHwnd(scope);
        if (lv == IntPtr.Zero || !Decide.IsListViewClass(Native.Class(lv))) return null;
        // more than 5000 rows would not be read completely: then the ambiguity check is not sure, take the UIA walk
        if (!Native.TrySend(lv, Native.LVM_GETITEMCOUNT, 0, 0, 1000, out var cnt) || (int)(long)cnt > 5000) return null;
        var rows = Native.ListViewRows(lv, 0, 5000, out int total, cols: 1);
        if (total <= 0 || total > 5000 || rows.Count != total || dl.Over) return null;
        var found = new List<(IUIAutomationElement, int)>();
        for (int i = 0; i < rows.Count; i++)
        {
            var c0 = rows[i][0] ?? "";
            if (!Decide.RowMatches(c0, nm, nc)) continue;
            IUIAutomationElement el;
            try
            {
                using var cond = auto.CreatePropertyCondition(P_Aid, "ListViewItem-" + i);
                el = scope.FindFirstBuildCache(TreeScope.TreeScope_Children, cond, crSearch) ?? RowAtPoint(scope, lv, i);
            }
            catch { return null; }
            if (el == null)
            {
                // The proxy exposes no row elements at all (MMC on Server 2022: the list has no UIA children): walking
                // the tree cannot find the row either, it only runs into the time limit. Say so at once; act select,
                // verify, wait and menu context take the row natively (NativeRow), find lists it natively.
                bool anyUiaRow;
                try { using var fc = walker.GetFirstChildElementBuildCache(scope, crSearch); anyUiaRow = fc != null && Role(fc) is "ListItem" or "DataItem"; } catch { anyUiaRow = false; }
                if (anyUiaRow) return null;   // other proxy with rows: take the UIA walk
                var nat = new JsonArray();
                for (int j = i; j < rows.Count && nat.Count < Math.Max(20, need); j++)
                    if (Decide.RowMatches(rows[j][0] ?? "", nm, nc)) nat.Add(new JsonObject { ["role"] = "ListItem", ["name"] = rows[j][0], ["native_row"] = j });
                throw new ToolError("not_found", "the row exists only natively: the list's UI Automation proxy exposes no rows. " +
                    "act select, verify, wait and menu with context work on it natively",
                    new JsonObject { ["native_row_only"] = true, ["native_rows"] = nat, ["list_hwnd"] = (long)lv });
            }
            found.Add((el, 1));
            if (found.Count >= need) break;   // enough to decide (one, index, or ambiguous)
            if (dl.Over) return null;
        }
        return found;
    }

    /// UIA row element of a list view row without the "ListViewItem-<n>" AutomationId (MMC list views expose rows as
    /// DataItem): scroll the row into view, take the element at its screen point and climb to the direct child of the
    /// list. Two cheap calls instead of walking ~280 rows. null = not found this way.
    static IUIAutomationElement RowAtPoint(IUIAutomationElement list, IntPtr lv, int idx)
    {
        try
        {
            Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000);
            if (Native.ListViewItemPoint(lv, idx) is not { } pt) return null;
            var cur = auto.ElementFromPointBuildCache(new tagPOINT { x = pt.X, y = pt.Y }, crSearch);
            for (int i = 0; i < 4 && cur != null; i++)
            {
                var parent = walker.GetParentElement(cur);
                if (parent == null) return null;
                if (auto.CompareElements(parent, list) != 0) return Cached(cur, crSearch);
                cur = parent;
            }
        }
        catch { }
        return null;
    }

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
        if (role != null && !string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase) && !string.Equals(role, "DataItem", StringComparison.OrdinalIgnoreCase)) return null;
        string nm = s.Str("name"), nc = s.Str("name_contains");
        if (nm == null && nc == null) return null;
        // without index the row must be unique, as for One (ambiguous_target), not silently the first of several
        int index = s.Int("index", -1);
        var hits = new List<(IntPtr lv, int idx, string name)>();
        foreach (var lv in Native.ChildrenOfClass(w.H, Decide.IsListViewClass))
        {
            var rows = Native.ListViewRows(lv, 0, 5000, out _, cols: 1);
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
            if (c == "SysTreeView32" || Decide.IsListViewClass(c)) return Native.IsWindowEnabled(h);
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
                    int attemptMs = Decide.AttemptMs(slow, left);
                    int nextPause = Decide.ReadyPollMs(dl.Ms);
                    bool collectHints = dl.Ms + nextPause >= totalMs || left <= 2500;
                    var e = One(w, sel, new Deadline(attemptMs), out id, collectHints: collectHints);
                    if (!needEnabled || Enabled(e)) return e;
                    last = new ToolError("disabled", "Element is disabled" + (tries > 1 ? " (waited " + dl.Ms + " ms, " + tries + " attempts)" : "") +
                        "; if it becomes enabled later (program still working), act waits up to timeout_ms (max 120000)",
                        new JsonObject { ["target"] = Describe(e, id), ["waited_ms"] = dl.Ms });
                    if (Blocking(w) is JsonArray bw) { last.Extra["blocking_windows"] = bw; throw last; }
                }
                catch (ToolError te) when (te.Code == "not_found" || te.Code == "element_gone")
                {
                    if (te.Extra?["native_row_only"] != null) throw;   // no UIA element will ever appear: native path at once
                    string truncated = te.Extra?["truncated"]?.ToString();
                    slow = truncated == "time";
                    if (Decide.KeepDisabled(last?.Code, te.Code, truncated))
                        last.Extra["retry_truncated"] = truncated;
                    else last = te;
                    if (tries > 1 && te.Extra != null) te.Extra["attempts"] = tries;
                }
                int pause = Decide.ReadyPollMs(dl.Ms);
                if (dl.Ms + pause >= totalMs) throw last;
                Thread.Sleep(pause);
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
        var l = Wins.ForPid(w.Pid).Where(x => x.H != w.H && !x.IsMenu && Native.IsWindowEnabled(x.H) && (!enabled || x.Owner == w.H)).ToList();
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
            var parent = walker.GetParentElementBuildCache(e, crLayout);
            if (parent == null) return null;
            var key = RidKey(parent) ?? "";
            if (!cache.TryGetValue(key, out var sib))
                cache[key] = sib = Walk(parent, 200, 1, 200, 0, new Deadline(600), out _, cache: crLayout).Skip(1)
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
        var sel = a["target"] ?? a["query"] ?? throw TargetMissing(a);   // "query": a common guess for the selector
        int max = Math.Max(1, a.Int("max", a.Int("max_results", 20)));
        bool rects = a.Bool("rects", false);
        List<(IUIAutomationElement e, int depth)> found;
        string trunc;
        var nearPool = new List<IUIAutomationElement>();
        try { found = Search(w, sel, dl, max + 1, out trunc, nearPool); }   // one more: are there further matches?
        catch (ToolError te) when (te.Extra?["native_row_only"] != null)
        {
            var rows = new JsonArray(te.Extra["native_rows"].AsArray().Take(max).Select(x => x.DeepClone()).ToArray());
            bool cut = te.Extra["native_rows"].AsArray().Count > max;
            return new JsonObject { ["window"] = w.ToJson(), ["count"] = rows.Count, ["matches"] = rows, ["truncated"] = cut ? "max" : null,
                ["ms"] = dl.Ms, ["hint"] = "rows read natively (no UI Automation elements, so no IDs): act select, verify, wait and menu with " +
                "context accept the same selector" };
        }
        var arr = new JsonArray();
        var texts = new Dictionary<string, List<(string, double[])>>();   // texts per parent: walked once for all fields
        bool isRef = IsRefSelector(sel);
        foreach (var f in found.Take(max))
        {
            var el = isRef ? f.e : Cached(f.e);
            var d = Describe(el, NewRef(el, (long)w.H));
            if (rects && Get(el, P_Rect) is double[] r && r.Length == 4) d["rect"] = new JsonArray((int)r[0], (int)r[1], (int)r[2], (int)r[3]);
            if (FieldRoles.Contains(Role(el)) && !dl.Over && LabelOf(el, texts) is string lb && Decide.LabelDiffers(lb, S(el, P_Name))) d["label"] = lb;
            if (Role(el) == "ComboBox" && NativeHwnd(el) is var ch && ch != IntPtr.Zero && IsComboClass(Native.Class(ch)))
                d["items_count"] = Native.ComboCount(ch);   // UIA lists at most max_children entries; this is the real number
            if (!dl.Over && !Decide.IsInteractive(B(el, P_HasInvoke), B(el, P_HasToggle), B(el, P_HasExpand), B(el, P_HasSelItem), B(el, P_HasValue), B(el, P_HasRange))
                && !Decide.IsContainerRole(Role(el)) && InvokableAncestor(el, w) is JsonObject anc)
                d["invokable_ancestor"] = anc;
            arr.Add(d);
        }
        if (found.Count > max) trunc = "max";
        var fr = new JsonObject { ["window"] = w.ToJson(), ["count"] = arr.Count, ["matches"] = arr, ["truncated"] = trunc, ["ms"] = dl.Ms };
        if (trunc == "max") fr["hint"] = "more than " + max + " elements match: raise max or make the selector more specific";
        if (arr.Count == 0 && WebEmpty(w) && !a.Bool("_woken", false) && WakeForWeb(w))
        {
            var again = (JsonObject)a.DeepClone();
            again["_woken"] = true;
            var r2 = Find(again);
            r2["display_woken"] = true;
            return r2;
        }
        if (arr.Count == 0 && WebEmpty(w)) { fr["web_content"] = "none"; fr["hint"] = WebEmptyHint; }
        else if (arr.Count == 0 && Native.IsIconic(w.H)) { fr["minimized"] = true; fr["hint"] = MinimizedHint; }
        else if (arr.Count == 0) AttachNearHints(fr, w, sel, nearPool);
        return fr;
    }

    /// Attach compact diagnostic hints (aid_matches / closest) from elements already sampled with crSearch during
    /// Stage 1 of Search. Never fabricates matches or changes the caller's count/error code.
    static void AttachNearHints(JsonObject target, Win w, JsonNode sel, List<IUIAutomationElement> pool)
    {
        if (pool == null || pool.Count == 0 || sel is not JsonObject s || s.Str("aid") != null) return;
        var wantName = s.Str("name");
        var wantContains = s.Str("name_contains");
        if (wantName == null && wantContains == null) return;
        var elems = new List<Decide.NearElem>(pool.Count);
        var seen = new HashSet<string>();
        for (int i = 0; i < pool.Count; i++)
        {
            try
            {
                var e = pool[i];
                if (RidKey(e) is string k && !seen.Add(k)) continue;
                elems.Add(new Decide.NearElem(i, Role(e), S(e, P_Name), S(e, P_Aid)));
            }
            catch (COMException) { }
        }
        var (aidIdx, closeIdx) = Decide.RankNearMatches(elems, wantName, wantContains, s.Str("role"));
        JsonArray build(List<int> idxs)
        {
            var a = new JsonArray();
            foreach (var idx in idxs)
            {
                try
                {
                    var ce = Cached(pool[idx]);
                    a.Add(Describe(ce, NewRef(ce, (long)w.H)));
                }
                catch (COMException) { }
            }
            return a;
        }
        var aids = aidIdx.Count > 0 ? build(aidIdx) : null;
        var close = closeIdx.Count > 0 ? build(closeIdx) : null;
        if (aids != null && aids.Count > 0) target["aid_matches"] = aids;
        if (close != null && close.Count > 0) target["closest"] = close;
        if (target["hint"] == null)
        {
            bool hasA = aids != null && aids.Count > 0;
            bool hasC = close != null && close.Count > 0;
            if (hasA && hasC) target["hint"] = "no exact match; see aid_matches (use aid instead of name) and closest";
            else if (hasA) target["hint"] = "no exact match; see aid_matches (use aid instead of name)";
            else if (hasC) target["hint"] = "no exact match; see closest";
        }
    }

    const string MinimizedHint = "The target window is minimized; some apps hide their UI tree until restored";

    const string WebEmptyHint = "Browser window without web content for UI Automation: Chromium (Edge, Chrome, Electron) stops exposing " +
        "the page while the window is occluded or in the background (native window occlusion). Bring it to the front (cua-driver bring_to_front, or act focus on " +
        "one of its elements such as the address bar) and read again, or start the browser with --disable-features=CalculateNativeWinOcclusion";

    /// A Chromium window without web content that is neither minimized nor occluded: if the desktop has not been drawn
    /// for a while (display off after idle, a VM console nobody views), Chromium's own occlusion check counts the window
    /// as hidden and switches its page accessibility off. Wake the display (empty mouse move, as for desktop captures)
    /// and give the page a moment. Real case: a lab VM reported 18 instead of 36 elements until the display was woken.
    static bool WakeForWeb(Win w)
    {
        if (w.Cls != "Chrome_WidgetWin_1" || Native.IsIconic(w.H)) return false;
        // really in the background (another window lies over it): waking the display would not help
        if (Native.GetForegroundWindow() != w.H && !Capture.Unobstructed(w.H)) return false;
        if (!Capture.WakeIfIdle(Decide.WebWakeComposeAgeMs)) return false;
        var dl = new Deadline(1500);
        while (!dl.Over && WebEmpty(w)) Thread.Sleep(100);
        return true;
    }

    /// Chromium window whose renderer windows all have no UIA content (or that has none): its page is not readable.
    static bool WebEmpty(Win w)
    {
        if (w.Cls != "Chrome_WidgetWin_1") return false;
        try
        {
            foreach (var h in Native.ChildrenOfClass(w.H, "Chrome_RenderWidgetHostHWND"))
            {
                using var root = auto.ElementFromHandleBuildCache(h, crSearch);
                using var first = walker.GetFirstChildElement(root);
                if (first != null) return false;
            }
            return true;
        }
        catch { return false; }
    }

    // ------------------------------------------------------------ Verification after actions

    /// Short fingerprint of the window content (bounded) to detect "something changed".
    /// covered: filled with the RuntimeIds of all elements when the walk saw the whole window (nothing cut off).
    static string Signature(IntPtr h, int maxEl = 250, int ms = 1200, bool values = true, string excludeRid = null, HashSet<string> covered = null, Func<IUIAutomationElement, bool> leaveOut = null)
    {
        try { return Signature(auto.ElementFromHandleBuildCache(h, values ? crSig : crSigNoVal), maxEl, ms, values, excludeRid, covered, leaveOut); }
        catch { return null; }
    }

    /// Surroundings of an element in web content (four levels up), as signature: pages nest deeper and wider than the
    /// window signature reaches, so a button that only changes the field next to it was reported as unchanged. null: not a browser window.
    static (Func<string> now, string before)? NearSignature(Win w, IUIAutomationElement e, HashSet<string> covered = null)
    {
        if (w.Cls != "Chrome_WidgetWin_1" && w.Cls != Decide.GeckoClass) return null;
        // small page: the window signature saw everything, the element and with it all its surroundings included
        if (covered != null && RidKey(e) is string ek && covered.Contains(ek)) return null;
        try
        {
            var up = e;
            for (int i = 0; i < 4; i++)
            {
                var p = walker.GetParentElementBuildCache(up, crSearch);
                if (p == null || I(p, P_Ctl) is 50030 or 50032) break;   // Document, Window
                up = p;
            }
            string now() => Signature(Cached(up, crSig), 150, 600, true);
            return now() is string s ? (now, s) : null;
        }
        catch { return null; }
    }

    static string Signature(IUIAutomationElement root, int maxEl, int ms, bool values, string excludeRid = null, HashSet<string> covered = null, Func<IUIAutomationElement, bool> leaveOut = null)
    {
        try
        {
            // excludeRid: leave out this element and its subtree (the field that was just written: its own list items,
            // edit part and selection state are not a reaction of the window)
            Func<IUIAutomationElement, bool> skip = excludeRid == null ? leaveOut
                : e => RidKey(e) == excludeRid || (leaveOut != null && leaveOut(e));
            // Win32 list views: rows, cells and selection natively instead of through the UIA proxy. One proxy call per
            // cell made the signature of a console window with a short list cost a second and cut longer lists off by time.
            Dictionary<string, IntPtr> lists = null;
            Func<IUIAutomationElement, bool> noDescend = e =>
            {
                if (skip != null && skip(e)) return true;
                if (!ListRoles.Contains(Role(e)) || RidKey(e) is not string k) return false;
                var h = NativeHwnd(e);
                if (h == IntPtr.Zero || !Decide.IsListViewClass(Native.Class(h))) return false;
                (lists ??= new())[k] = h;
                return true;
            };
            var sigDl = new Deadline(ms);
            var nodes = Walk(root, maxEl, 12, 60, 0, sigDl, out var trunc, noDescend: noDescend, cache: values ? crSig : crSigNoVal);
            var sb = new StringBuilder();
            bool complete = trunc == null, cut = trunc == "time";
            foreach (var n in nodes)
            {
                if (skip != null && n.Parent >= 0 && skip(n.E)) continue;
                sb.Append(Role(n.E)).Append('|').Append(S(n.E, P_Name)).Append('|').Append(I(n.E, P_Toggle)).Append(I(n.E, P_Expand))
                  .Append(B(n.E, P_Selected) ? 's' : '-').Append(B(n.E, P_Enabled) ? 'e' : 'd');
                if (values && !IsSecret(n.E)) sb.Append('|').Append(S(n.E, P_Value));
                sb.Append('\n');
                bool nativeList = false;
                if (lists != null && RidKey(n.E) is string lk && lists.TryGetValue(lk, out var lv))
                {
                    nativeList = true;
                    // Rows with their check box state (lists with check boxes: a tick is a change) and up to
                    // SigListCols columns, inside the time budget of this signature (at least 150 ms for the list).
                    var states = new List<int>();
                    var rows = Native.ListViewRows(lv, 0, Decide.SigListRows, out int total, states: states,
                        budgetMs: Math.Max(150, sigDl.Left), maxCols: Decide.SigListCols);
                    cut |= total < 0 || rows.Count < Math.Min(total, Decide.SigListRows);
                    // A list that does not answer both times gives the same line before and after. One that answers
                    // only one of the two times, or is cut off at a different row, reads as a change (as a UIA walk
                    // cut off by time did before).
                    sb.Append("LV|").Append(total < 0 ? "?" : total.ToString()).Append('|')
                      .Append(total < 0 ? "" : string.Join(",", Native.ListViewSelected(lv, 20))).Append('\n');
                    for (int ri = 0; ri < rows.Count; ri++)
                        sb.Append(ri < states.Count ? states[ri] : 0).Append('\t').Append(string.Join("\t", rows[ri])).Append('\n');
                }
                if (n.DepthCut || n.More || n.Err != null || (n.Pending && !nativeList)) complete = false;
            }
            if (covered != null && complete)
                foreach (var n in nodes) if (RidKey(n.E) is string ck) covered.Add(ck);
            return (cut ? "T\n" : "C\n") + sb;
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

    static List<Win> FilterOpened(Win w, List<Win> allOpened)
    {
        if (allOpened.Count == 0) return new();
        var opened = allOpened.Where(x => !IsWinFormsMenu(x)).ToList();
        if (opened.Count > 0)
        {
            // also windows of a program that w's process started (menu "Configure ..." runs a separate EXE)
            var pp = Native.ParentPids(opened.Where(x => x.Pid != w.Pid).Select(x => x.Pid));
            opened = opened.Where(x => x.Pid == w.Pid || x.Owner == w.H || (pp.TryGetValue(x.Pid, out var ppid) && ppid == w.Pid)).ToList();
        }
        return opened;
    }

    class Verify
    {
        public string Effect;
        public List<Win> Opened = new(), Closed = new();
        /// All newly appeared windows on the last poll (including non-allowed ones), reused by HiddenOpened without another Wins.All().
        public List<Win> AllOpened;
        /// "unchanged" was decided early because the program stayed silent (verify fast with WinEvent hooks), not at the budget end.
        public bool Quiet;
        /// verify events: object events of the program since the action (-1: not counted).
        public long Events = -1;
        /// verify events: the budget ended while the program did not answer, so its silence says nothing.
        public bool Busy;
    }

    /// Waits up to verifyMs for an effect. want(): desired element state reached (or null = not checkable).
    /// ev: object events of the window's process, watched since before the action. Events only wake the loop early and
    /// trigger a signature check once a burst has settled; a silent program (no window or object event for quietMs,
    /// the last state/signature check unchanged, the window responsive) ends the wait early as "unchanged".
    /// look: another signature than that of the whole window, taken like sig0.
    static Verify WaitEffect(Win w, List<Win> before, int verifyMs, Func<bool?> want, string sig0, bool expectMenu = false,
                             (Func<string> now, string before)? near = null, string verifyMode = "full", bool wantImmediate = false,
                             WinEvents.Watch ev = null, int quietMs = 0, long evSeq0 = -1, Func<string> look = null)
    {
        var dl = new Deadline(verifyMs);
        var v = new Verify();
        var beforeSet = before.Select(x => x.H).ToHashSet();
        long lastSig = -1000;
        int closeGrace = Decide.CloseGraceMs(verifyMode);
        bool first = true;
        bool hooked = ev != null && ev.Hooked;
        if (!hooked) quietMs = 0;
        long evAtSig = long.MinValue;          // process event count at the last signature check
        long lastSigCost = 0;                  // how long the last signature walk took
        while (true)
        {
            bool? st0 = null;
            if (first && wantImmediate && want != null)
            {
                first = false;
                bool skipSleep = false;
                try { st0 = want(); skipSleep = st0 == true; } catch (COMException) { skipSleep = true; }
                if (!skipSleep) WinEvents.Sleep(Decide.EffectPollMs(dl.Ms));
            }
            else
            {
                first = false;
                WinEvents.Sleep(Decide.EffectPollMs(dl.Ms));
            }
            Wins.PollDiff(before, beforeSet, out var allOpened, out var closed);
            v.AllOpened = allOpened;
            var opened = FilterOpened(w, allOpened);
            if (closed.Any(x => x.H == w.H)) { v.Effect = "window_closed"; v.Closed = closed; v.Opened = opened; return v; }
            if (opened.Any(x => expectMenu || !x.IsMenu)) { Thread.Sleep(verifyMode == "full" ? 120 : 50); v.Effect = "window_opened"; v.Opened = opened; v.Closed = closed; return v; }
            if (closed.Count > 0 && closed.Any(x => x.Pid == w.Pid && !x.IsMenu)) { v.Effect = "window_closed"; v.Closed = closed; return v; }
            var st = st0 == true ? true : want?.Invoke();
            if (st == true) { v.Effect = "changed"; return v; }
            long evNow = hooked ? ev.Seq : 0;
            if (verifyMode == "events" && hooked)
            {
                // nothing is read from the window: the program's own events since the action decide. With a checkable
                // target state (toggle, expand, select, value) that state decides and silence only ends the wait.
                v.Events = evNow - evSeq0;
                if (want == null)
                {
                    var verdict = Decide.EventsVerdict(v.Events, ev.SinceLastMs, dl.Ms, WinEvents.SinceWindowMs, dl.Over);
                    // a program busy inside its handler raises no events: silence then proves nothing
                    if (verdict == "silent" && !Native.Responsive(w.H, 150))
                    {
                        if (!dl.Over) continue;
                        v.Effect = "unchanged"; v.Busy = true; return v;
                    }
                    if (verdict != null) { v.Effect = verdict; return v; }
                }
                else if (dl.Over) { v.Effect = "unchanged"; return v; }
                else if (Decide.QuietEnough(dl.Ms, ev.SinceLastMs, WinEvents.SinceWindowMs, Decide.EventsQuietMs) && Native.Responsive(w.H, 150))
                {
                    v.Effect = "unchanged"; v.Quiet = true; return v;
                }
                continue;
            }
            // a burst of object events has settled: look now instead of waiting for the next interval, but leave the
            // program at least as much time as the last look took (a slow provider is not kept busy by its own events)
            bool evDue = hooked && evNow != evAtSig && ev.SinceLastMs >= Decide.EventSettleMs
                         && dl.Ms - lastSig - lastSigCost >= Math.Max(Decide.EventSettleMs, lastSigCost);
            if (sig0 != null && (evDue || dl.Ms - lastSig >= Decide.SigIntervalMs(dl.Ms, verifyMode)))
            {
                lastSig = dl.Ms;
                evAtSig = evNow;
                // never run past the budget: a signature of a slow program (MMC list proxies) takes up to 1.2 s; a cut-off
                // signature is compared on its common prefix
                var s1 = look != null ? look() : Signature(w.H, ms: (int)Math.Clamp(dl.Left, 150, Decide.SigBudgetMs(verifyMode)));
                lastSigCost = dl.Ms - lastSig;
                if (Decide.SignatureDiffers(sig0, s1) || (near is { } nr && Decide.SignatureDiffers(nr.before, NearNow(nr.now))))
                {
                    if (closeGrace > 0)
                    {
                        // The content changes first (button pressed, fields emptied), the dialog closes a moment later:
                        // real case "Save" reported "changed" although the dialog closed. Look again briefly.
                        var g = new Deadline(closeGrace);
                        while (!g.Over)
                        {
                            WinEvents.Sleep((int)Math.Min(70, Math.Max(1, g.Left)));
                            Wins.PollDiff(before, beforeSet, out var allOp2, out var cl2);
                            v.AllOpened = allOp2;
                            if (cl2.Any(x => x.H == w.H)) { v.Effect = "window_closed"; v.Closed = cl2; return v; }
                            var o2 = FilterOpened(w, allOp2).Where(x => expectMenu || !x.IsMenu).ToList();
                            if (o2.Count > 0) { v.Effect = "window_opened"; v.Opened = o2; v.Closed = cl2; return v; }
                            // the program raised events since the action started and has been quiet for the whole of
                            // this look-again time (GraceQuiet: at least 150 ms): nothing is closing
                            if (hooked && evSeq0 >= 0 && ev.Seq > evSeq0
                                && Decide.GraceQuiet(g.Ms, ev.SinceLastMs, WinEvents.SinceWindowMs)
                                && Native.Responsive(w.H, 100)) break;
                        }
                    }
                    v.Effect = "changed"; return v;
                }
            }
            if (dl.Over) { v.Effect = "unchanged"; return v; }
            if (quietMs > 0 && Decide.QuietEnough(dl.Ms, ev.SinceLastMs, WinEvents.SinceWindowMs, quietMs)
                && (sig0 == null || evAtSig == evNow) && Native.Responsive(w.H, 150))
            {
                v.Effect = "unchanged"; v.Quiet = true; return v;
            }
        }
    }

    /// The action started another program (a separate EXE): its window can take seconds (real cases: "Monitor" and "Configure"
    /// in setup programs, 5 to 10 s). Waits for it instead of reporting that nothing happened. Null: none was started.
    static Verify StartedProgram(Win w, HashSet<int> kids0, int ms, out string[] exes)
    {
        var kids = Native.ChildProcesses(w.Pid).Where(x => !kids0.Contains(x.pid)).ToList();
        exes = kids.Select(x => x.exe).ToArray();
        if (kids.Count == 0) return null;
        var pids = kids.Select(x => x.pid).ToHashSet();
        for (var dl = new Deadline(ms); ; WinEvents.Sleep(200))
        {
            var open = Wins.All().Where(x => pids.Contains(x.Pid)).ToList();
            if (open.Count > 0) return new Verify { Effect = "window_opened", Opened = open };
            if (dl.Over) return new Verify { Effect = "process_started" };
        }
    }

    static string NearNow(Func<string> f) { try { return f(); } catch { return null; } }

    /// Walks up at most 5 parents to find the nearest clickable/selectable ancestor of a non-interactive hit
    /// (e.g. a Text or Image inside a Button, TabItem, or ListItem). Returns a flat Describe object with a usable ID.
    static JsonObject InvokableAncestor(IUIAutomationElement e, Win w)
    {
        try
        {
            var cur = walker.GetParentElementBuildCache(e, cr);
            for (int i = 0; i < 5 && cur != null; i++)
            {
                var r = Role(cur);
                if (Decide.StopsAncestorWalk(r)) return null;
                if (Decide.IsInvokableAncestor(r, B(cur, P_HasInvoke), B(cur, P_HasToggle), B(cur, P_HasExpand), B(cur, P_HasSelItem)))
                    return Describe(cur, NewRef(cur, (long)w.H));
                cur = walker.GetParentElementBuildCache(cur, cr);
            }
        }
        catch { }
        return null;
    }

    /// The element sits inside a TitleBar control (UIA ControlType 50037), e.g. the window's Close button.
    static bool InTitleBar(IUIAutomationElement e)
    {
        try
        {
            var cur = walker.GetParentElementBuildCache(e, crSearch);
            for (int i = 0; i < 6 && cur != null; i++)
            {
                if (I(cur, P_Ctl) == 50037) return true;
                cur = walker.GetParentElementBuildCache(cur, crSearch);
            }
        }
        catch { }
        return false;
    }

    static IntPtr NativeHwnd(IUIAutomationElement e)
    {
        if (Get(e, P_Hwnd) is int h) return (IntPtr)h;
        try { return e.CurrentNativeWindowHandle; } catch { return IntPtr.Zero; }
    }

    static int[] RuntimeId(IUIAutomationElement e)
    {
        if (Get(e, P_Rid) is int[] r) return r;
        try { return (int[])e.GetRuntimeId(); } catch { return null; }
    }

    static IntPtr NativeAncestor(IUIAutomationElement e)
    {
        var cur = e;
        for (int i = 0; i < 12 && cur != null; i++)
        {
            var h = NativeHwnd(cur);
            if (h != IntPtr.Zero) return h;
            try { cur = walker.GetParentElementBuildCache(cur, crSearch); } catch { return IntPtr.Zero; }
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
}

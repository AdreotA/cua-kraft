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
        var afterRead = Decide.ParseAfterRead(a.Str("after_read"));
        if (afterRead == "invalid") throw new ToolError("bad_args", "after_read: auto | diff | tree | compact");
        bool afterCompact = a.Bool("compact", false);
        int tmo = Math.Min(a.Int("timeout_ms", 10000), MaxWaitMs);
        if (a["any"] != null) return WaitAny(a, tmo, afterRead, afterCompact);
        if (a["window"] == null) throw new ToolError("bad_args", "window or any missing");
        var dl = new Deadline(tmo);
        bool gone = a.Bool("gone", false);
        bool? wantEnabled = a.Flag("enabled");
        (a["element"] as JsonObject)?.CheckElement();
        int polls = 0;
        using var evh = new WinEvents.Holder();   // wake on window events and on object events of the watched program
        while (true)
        {
            polls++;
            Win w = null;
            ToolError err = null;
            try { w = Wins.Resolve(a["window"]); } catch (ToolError te) when (te.Code != "bad_args") { err = te; }
            if (w != null && a["element"] != null) evh.Follow(w.Pid);
            if (a["element"] == null)
            {
                if (!gone && w != null)
                {
                    var r = new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["ms"] = dl.Ms, ["polls"] = polls };
                    if (afterRead != null) AttachAfterRead(r, w, afterRead, afterCompact);
                    return r;
                }
                if (gone && err?.Code == "window_not_found")
                    return new JsonObject { ["met"] = true, ["ms"] = dl.Ms, ["polls"] = polls };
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
                try { f = Search(w, a["element"], new Deadline(1500), 1, out trunc); } catch (ToolError te) when (!Decide.WaitFailFast(te.Code)) { }
                if (!gone && f?.Count > 0)
                {
                    var el = IsRefSelector(a["element"]) ? f[0].e : Cached(f[0].e);
                    if (wantEnabled == null || Enabled(el) == wantEnabled.Value)
                    {
                        var r = new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["element"] = Describe(el, NewRef(el, (long)w.H)), ["ms"] = dl.Ms, ["polls"] = polls };
                        if (afterRead != null) AttachAfterRead(r, w, afterRead, afterCompact);
                        return r;
                    }
                }
                if (!gone && (f == null || f.Count == 0) && wantEnabled != false)
                {
                    JsonObject row = null;
                    try { if (NativeRow(w, a["element"]) is { } nr) row = new JsonObject { ["role"] = "ListItem", ["name"] = nr.name, ["native_row"] = nr.idx }; }
                    catch (ToolError te) when (te.Code == "ambiguous_target") { row = new JsonObject { ["role"] = "ListItem", ["candidates"] = te.Extra?["candidates"]?.DeepClone() }; }
                    if (row != null)
                    {
                        var r = new JsonObject { ["met"] = true, ["window"] = w.ToJson(), ["element"] = row, ["ms"] = dl.Ms, ["polls"] = polls };
                        if (afterRead != null) AttachAfterRead(r, w, afterRead, afterCompact);
                        return r;
                    }
                }
                // gone only from a complete search: a search cut off by time proves nothing; rows that UIA does not expose
                // are checked natively
                if (gone && f != null && f.Count == 0 && trunc == null && !NativeRowPresent(w, a["element"]))
                {
                    var r = new JsonObject { ["met"] = true, ["ms"] = dl.Ms, ["polls"] = polls };
                    if (afterRead != null) AttachAfterRead(r, w, afterRead, afterCompact);
                    return r;
                }
            }
            if (dl.Over)
                throw new ToolError("wait_timeout", "Condition not met after " + tmo + " ms" + WaitLimit(a),
                    new JsonObject { ["windows_now"] = Wins.Listing(Wins.All(), 12), ["polls"] = polls });
            WinEvents.Sleep(Decide.WaitPollMs(dl.Ms));
        }
    }

    const int MaxWaitMs = 60000;

    static string WaitLimit(JsonObject a) =>
        a.Int("timeout_ms", 0) > MaxWaitMs ? " (the limit of one call; repeat the call to wait longer)" : "";

    /// Windows that were open before the wait and got a matching title since: installers keep their window and only change
    /// its title ("...: Installing" to "...: Completed").
    static List<Win> Retitled(List<Win> before, JsonObject filter) =>
        before.Where(x => Native.Text(x.H) != x.Title && !x.IsMenu && !IsWinFormsMenu(x) && x.Allowed && !MatchesWindowFilter(x, filter))
            .Select(x => Wins.TryFromHwnd(x.H)).Where(x => x != null && x.Allowed && MatchesWindowFilter(x, filter)).ToList();

    static bool MatchesWindowFilter(Win x, JsonObject sel)
    {
        if (Decide.ArgLong(sel["hwnd"]) is long h) return (long)x.H == h;
        if (sel.Str("process") is string p && !string.Equals(x.Proc, p, StringComparison.OrdinalIgnoreCase)) return false;
        if (sel.Str("title") is string t && !string.Equals(x.Title, t, StringComparison.OrdinalIgnoreCase)) return false;
        if (sel.Str("title_contains") is string tc && !x.Title.Contains(tc, StringComparison.OrdinalIgnoreCase)) return false;
        if (sel.Str("class") is string c && !string.Equals(x.Cls, c, StringComparison.OrdinalIgnoreCase)) return false;
        if (sel["pid"] != null && x.Pid != sel.Int("pid", 0)) return false;
        return true;
    }

    /// Wait until ANY condition in a["any"] holds (element appears/disappears/becomes enabled, new window opens,
    /// watched window closes, or window content changes). Eliminates LLM polling loops on wizards and progress dialogs.
    static JsonObject WaitAny(JsonObject a, int tmo, string afterRead, bool afterCompact)
    {
        var arr = a["any"] as JsonArray ?? throw new ToolError("bad_args", "any must be a list of conditions");
        if (arr.Count == 0 || arr.Count > 20) throw new ToolError("bad_args", "any needs 1 to 20 conditions");
        var conds = new List<(int idx, string kind, JsonObject obj)>();
        bool needBefore = false, needSig = false;
        for (int i = 0; i < arr.Count; i++)
        {
            var c = arr[i] as JsonObject ?? throw new ToolError("bad_args", "any[" + i + "] must be an object");
            var kind = Decide.WaitAnyKind(c["element"] != null, c["window_opened"] != null, c["window_closed"] != null, c["changed"] != null);
            if (kind == null)
                throw new ToolError("bad_args", "any[" + i + "] must have exactly one of: element, window_opened, window_closed, changed");
            if (kind is "element" or "window_closed" or "changed" && a["window"] == null && c["window"] == null)
                throw new ToolError("bad_args", "any[" + i + "] (" + kind + ") needs window");
            if (kind == "window_opened")
            {
                needBefore = true;
                if (c["window_opened"] is JsonObject f) { f.CheckWindow(); f.Int("pid", 0); }
            }
            c.Flag("enabled"); c.Flag("gone"); (c["element"] as JsonObject)?.CheckElement();   // a value of the wrong type is an error now, not after the first match
            if (kind == "changed") needSig = true;
            conds.Add((i, kind, c));
        }
        var beforeWins = needBefore ? Wins.All() : null;
        var beforeSet = beforeWins?.Select(x => x.H).ToHashSet();
        Win w0 = null;
        if (a["window"] != null) { try { w0 = Wins.Resolve(a["window"]); } catch (ToolError te) when (te.Code != "bad_args") { } }
        string sig0 = needSig && w0 != null && Native.Responsive(w0.H, 500) ? Signature(w0.H) : null;
        // Pre-compute element selectors on the shared window that can be resolved in one MultiSearch walk per poll.
        var batchQueries = new List<(string key, JsonObject sel, int need)>();
        var batchSeen = new HashSet<string>();
        bool batchStopOnAny = true;
        foreach (var (_, kind, c) in conds)
        {
            if (kind != "element" || c["window"] != null || !CanBatchSearch(c["element"])) continue;
            if (c.Bool("gone", false) || c["enabled"] != null) batchStopOnAny = false;
            var k = c["element"].ToJsonString();
            if (!batchSeen.Add(k)) continue;
            var so = (JsonObject)c["element"];
            int eidx = so.Int("index", -1);
            batchQueries.Add((k, so, eidx >= 0 ? eidx + 1 : 1));
        }
        var dl = new Deadline(tmo);
        long lastSig = -1000;
        int polls = 0;
        using var evh = new WinEvents.Holder();   // wake on window events and on object events of the watched program
        while (true)
        {
            polls++;
            Win w = null;
            ToolError werr = null;
            bool wResponsive = false;
            if (a["window"] != null)
            {
                try { w = Wins.Resolve(a["window"]); } catch (ToolError te) when (te.Code != "bad_args") { werr = te; }
                if (w != null && (needSig || conds.Any(x => x.kind == "element"))) evh.Follow(w.Pid);
                if (w != null) wResponsive = Native.Responsive(w.H, 500);
                if (sig0 == null && needSig && w != null && wResponsive) sig0 = Signature(w.H);
            }
            List<Win> openedNow = null;
            if (needBefore) Wins.PollDiff(beforeWins, beforeSet, out openedNow, out _);
            Dictionary<string, (List<(IUIAutomationElement e, int depth)> found, string trunc)> batched = null;
            if (w != null && wResponsive && batchQueries.Count >= 2)
            {
                try { batched = MultiSearch(w, batchQueries, new Deadline(1500), stopOnAny: batchStopOnAny); } catch (ToolError te) when (!Decide.WaitFailFast(te.Code)) { }
            }
            foreach (var (idx, kind, c) in conds)
            {
                if (kind == "window_closed")
                {
                    Win cw = w;
                    ToolError cerr = werr;
                    if (c["window"] != null) { cw = null; cerr = null; try { cw = Wins.Resolve(c["window"]); } catch (ToolError te) when (te.Code != "bad_args") { cerr = te; } }
                    if (cerr?.Code == "window_not_found")
                    {
                        var r = new JsonObject { ["met"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind }, ["ms"] = dl.Ms, ["polls"] = polls };
                        if (afterRead != null && w0 != null) AttachAfterRead(r, w0, afterRead, afterCompact, closed: true);
                        return r;
                    }
                }
                else if (kind == "window_opened")
                {
                    var opened = openedNow.Where(x => !x.IsMenu && !IsWinFormsMenu(x) && x.Allowed).ToList();
                    bool retitled = false;
                    if (c["window_opened"] is JsonObject wf)
                    {
                        opened = opened.Where(x => MatchesWindowFilter(x, wf)).ToList();
                        if (opened.Count == 0) retitled = (opened = Retitled(beforeWins, wf)).Count > 0;
                    }
                    else if (w0 != null && opened.Count > 0)
                    {
                        var pp = Native.ParentPids(opened.Where(x => x.Pid != w0.Pid).Select(x => x.Pid));
                        opened = opened.Where(x => x.Pid == w0.Pid || x.Owner == w0.H || (pp.TryGetValue(x.Pid, out var ppid) && ppid == w0.Pid)).ToList();
                    }
                    if (opened.Count > 0)
                    {
                        var r = new JsonObject
                        {
                            ["met"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind },
                            ["opened"] = Wins.Listing(opened, 8), ["ms"] = dl.Ms, ["polls"] = polls,
                        };
                        if (retitled) r["title_changed"] = true;   // the window was open before, its title matches only now
                        if (afterRead != null) AttachAfterRead(r, opened[0], afterRead, afterCompact, isNewWindow: true);
                        return r;
                    }
                }
                else if (kind == "changed")
                {
                    if (w != null && sig0 != null && dl.Ms - lastSig >= 250 && wResponsive)
                    {
                        lastSig = dl.Ms;
                        var s1 = Signature(w.H);
                        if (Decide.SignatureDiffers(sig0, s1))
                        {
                            var r = new JsonObject
                            {
                                ["met"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind },
                                ["window"] = w.ToJson(), ["ms"] = dl.Ms, ["polls"] = polls,
                            };
                            if (afterRead != null) AttachAfterRead(r, w, afterRead, afterCompact);
                            return r;
                        }
                    }
                }
                else if (kind == "element")
                {
                    Win ew = w;
                    ToolError eerr = werr;
                    bool resp = wResponsive;
                    if (c["window"] != null)
                    {
                        ew = null; eerr = null;
                        try { ew = Wins.Resolve(c["window"]); } catch (ToolError te) when (te.Code != "bad_args") { eerr = te; }
                        resp = ew != null && Native.Responsive(ew.H, 500);
                    }
                    bool egone = c.Bool("gone", false);
                    bool? wantEn = c.Flag("enabled");
                    if (egone && eerr?.Code == "window_not_found")
                    {
                        return new JsonObject
                        {
                            ["met"] = true, ["window_gone"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind },
                            ["ms"] = dl.Ms, ["polls"] = polls,
                        };
                    }
                    if (ew != null && resp)
                    {
                        List<(IUIAutomationElement e, int depth)> f = null;
                        string trunc = null;
                        int eidx = (c["element"] as JsonObject)?.Int("index", -1) ?? -1;
                        if (c["window"] == null && batched != null && batched.TryGetValue(c["element"].ToJsonString(), out var b))
                        {
                            f = b.found; trunc = b.trunc;
                        }
                        else
                        {
                            try { f = Search(ew, c["element"], new Deadline(1200), eidx >= 0 ? eidx + 1 : 1, out trunc); } catch (ToolError te) when (!Decide.WaitFailFast(te.Code)) { }
                        }
                        int pickIdx = eidx >= 0 ? eidx : 0;
                        if (!egone && f != null && f.Count > pickIdx)
                        {
                            var el = IsRefSelector(c["element"]) ? f[pickIdx].e : Cached(f[pickIdx].e);
                            if (wantEn == null || Enabled(el) == wantEn.Value)
                            {
                                var r = new JsonObject
                                {
                                    ["met"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind },
                                    ["window"] = ew.ToJson(), ["element"] = Describe(el, NewRef(el, (long)ew.H)),
                                    ["ms"] = dl.Ms, ["polls"] = polls,
                                };
                                if (afterRead != null) AttachAfterRead(r, ew, afterRead, afterCompact);
                                return r;
                            }
                        }
                        if (egone && f != null && f.Count == 0 && trunc == null && !NativeRowPresent(ew, c["element"]))
                        {
                            var r = new JsonObject
                            {
                                ["met"] = true, ["matched"] = new JsonObject { ["index"] = idx, ["kind"] = kind },
                                ["window"] = ew.ToJson(), ["ms"] = dl.Ms, ["polls"] = polls,
                            };
                            if (afterRead != null) AttachAfterRead(r, ew, afterRead, afterCompact);
                            return r;
                        }
                    }
                }
            }
            if (dl.Over)
            {
                var now = Wins.All();
                var extra = new JsonObject { ["windows_now"] = Wins.Listing(now, 12), ["polls"] = polls };
                var already = now.Where(x => beforeSet?.Contains(x.H) == true && !x.IsMenu &&
                    conds.Any(c => c.kind == "window_opened" && c.obj["window_opened"] is JsonObject f && MatchesWindowFilter(x, f))).ToList();
                if (already.Count > 0 && Wins.Listing(already, 8) is { Count: > 0 } al)
                {
                    extra["already_open"] = al;
                    extra["hint"] = "already_open matched before the wait started, so it did not count as opened: wait {window:{...}} returns at once for it";
                }
                throw new ToolError("wait_timeout", "None of the " + conds.Count + " conditions were met after " + tmo + " ms" + WaitLimit(a), extra);
            }
            WinEvents.Sleep(Decide.WaitPollMs(dl.Ms));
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
                foreach (var n in Walk(Root(w, crSearch), 60, 2, 30, 0, new Deadline(800), out _, cache: crSearch).Skip(1))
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

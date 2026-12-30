using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Tool: menu (part of the static partial class Uia, see Uia.cs)
static partial class Uia
{
    // ------------------------------------------------------------ Tool: menu (menu bar and context menu)

    static List<Win> Popups(int pid) => Wins.ForPid(pid).Where(x => x.IsMenu || IsXamlMenu(x) || IsWinFormsMenu(x)).ToList();

    /// Set while a context menu is opened and used. Menu bars of WinForms programs keep the way through the UIA children of
    /// the menu bar entry (UiaMenuPath).
    [ThreadStatic] static bool winFormsMenus;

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
            m = Walk(auto.ElementFromHandleBuildCache(x.H, crSearch), 80, 8, 40, 0, new Deadline(400), out _, cache: crSearch)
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

    /// Menus of WinForms programs (ContextMenuStrip, MenuStrip drop-downs) are untitled top-level windows of a WinForms class, not
    /// #32768 (real case: the context menu of a list was open, kraft reported "menu_not_opened"). Only a window whose root
    /// element is a Menu counts, or a ToolBar with menu entries (newer WinForms accessibility); a form without a title is a Window or Pane.
    static bool IsWinFormsMenu(Win x)
    {
        if (!winFormsMenus || !Decide.WinFormsMenuCandidate(x.Cls, x.Title)) return false;
        lock (xamlMenuCache)
            if (xamlMenuCache.TryGetValue(x.H, out var c) && (c.menu || Environment.TickCount64 - c.tick < 2000)) return c.menu;
        bool m;
        try
        {
            var root = auto.ElementFromHandleBuildCache(x.H, crSearch);
            m = Role(root) == "Menu";
            if (!m && Role(root) == "ToolBar")
            {
                m = Walk(root, 20, 1, 20, 0, new Deadline(400), out _, cache: crSearch).Any(n => Role(n.E) == "MenuItem");
                if (!m) return false;   // entries may still be missing: ask again next time
            }
        }
        catch (COMException) { return false; }   // window going or program busy: ask again next time
        lock (xamlMenuCache)
        {
            if (xamlMenuCache.Count > 200) xamlMenuCache.Clear();
            xamlMenuCache[x.H] = (m, Environment.TickCount64);
        }
        return m;
    }

    /// Entries of an open WinForms submenu, read below the entry that opened it.
    static List<(IUIAutomationElement e, string name, bool enabled)> SubItems(IUIAutomationElement parent)
    {
        var dl = new Deadline(1000);
        while (true)
        {
            var l = Walk(Cached(parent), 200, 4, 100, 0, new Deadline(800), out _).Skip(1).Where(n => Role(n.E) == "MenuItem")
                .Select(n => (n.E, S(n.E, P_Name), !(Get(n.E, P_Enabled) is bool b) || b)).ToList();
            if (l.Count > 0 || dl.Over) return l;
            Thread.Sleep(80);
        }
    }

    static Win WaitPopup(int pid, HashSet<IntPtr> known, int ms)
    {
        var dl = new Deadline(ms);
        while (!dl.Over)
        {
            var p = Popups(pid).FirstOrDefault(x => !known.Contains(x.H));
            if (p != null) { Thread.Sleep(30); return p; }
            Thread.Sleep(Decide.FastPollMs(dl.Ms));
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
        var afterRead = Decide.ParseAfterRead(a.Str("after_read"));
        if (afterRead == "invalid") throw new ToolError("bad_args", "after_read: auto | diff | tree | compact | visual | auto_visual");
        menuFired = false;
        winFormsMenus = a["context"] != null;
        try
        {
            var r = MenuRetry(a);
            if (afterRead != null)
            {
                Win w = null;
                try { w = Wins.Resolve(a["window"]); } catch (ToolError) { }
                AttachAfterRead(r, w, afterRead, a.Bool("compact", false));
            }
            return r;
        }
        finally { winFormsMenus = false; }
    }

    static JsonObject MenuRetry(JsonObject a)
    {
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
        var path = (a["path"] as JsonArray)?.Select(x => Decide.ArgText(x) ?? throw J.Bad("path", "a list of texts", x)).ToList();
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
        using var ev = WinEvents.WatchProcess(w.Pid);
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
                popup = NotSystemMenu(w, WaitPopup(w.Pid, known, 1500), steps);
                if (popup == null && Native.ListViewRowClient(nr.lv, nr.idx) is Native.POINT cp)
                {
                    Native.PostClick(nr.lv, cp, true);
                    steps.Add("right click (" + cp.X + "," + cp.Y + ") to SysListView32");
                    popup = NotSystemMenu(w, WaitPopup(w.Pid, known, 2500), steps);
                }
                if (popup == null) throw NoContextMenu("Context menu of the row did not open", w, steps, null);
            }
            if (e != null) popup = OpenContext(w, e, known, steps, a.Str("context_method"));
            start = 0;
            if (popup == null)
                throw NoContextMenu("Context menu did not open (ShowContextMenu and WM_CONTEXTMENU)", w, steps, Describe(e, cid));
        }
        else if (a.Str("method") != "uia" && NativeBarOpen(w, path[0], known, steps) is Win np)
        {
            // Win32 menu bar: opened natively like Alt+letter or Alt+arrow keys, no UIA call into the program
            if (path.Count == 1) return PopupListing(w, np, steps, a, t0);
            popup = np;
            start = 1;
        }
        else
        {
            // Menu bar: first path element as a MenuItem under a MenuBar (MMC: command bar)
            var root = Root(w, crSearch);
            IUIAutomationElement top = null;
            var nodes = Walk(root, 600, 6, 80, 0, dl, out _, e2 => Role(e2) == "MenuItem" && Wins.Norm(S(e2, P_Name)) == Wins.Norm(path[0]), cache: crSearch);
            top = nodes.Select(n => n.E).LastOrDefault(e2 => Role(e2) == "MenuItem" && Wins.Norm(S(e2, P_Name)) == Wins.Norm(path[0]));
            if (top != null) top = Cached(top);
            bool popupButton = false;
            if (top == null)
            {
                // WPF UIs (Server Manager): "Manage" is an expandable button, deep in the tree
                try
                {
                    var f = Search(w, new JsonObject { ["name"] = path[0] }, new Deadline(Math.Max(1000, 8000)), 6, out _);
                    top = f.Select(x => Cached(x.e)).FirstOrDefault(x => (Role(x) == "Button" || Role(x) == "SplitButton" || Role(x) == "MenuItem") && B(x, P_HasExpand));
                    popupButton = top != null && Role(top) != "MenuItem";
                }
                catch (ToolError) { }
            }
            if (popupButton && path.Count > 1)
            {
                var xp = Pat<IUIAutomationExpandCollapsePattern>(top, PT_Expand);
                Fire(() => xp.Expand());
                steps.Add(path[0] + ": Expand (popup button)");
                var wr0 = UiaMenuPath(w, top, path, steps, before, verifyMs, t0, a, ev);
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
                    var p1 = OpenTop(w, top, known, before, steps, path[0], out bool invoked, out bool uiaOpened);
                    if (p1 == null && invoked && !uiaOpened)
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
            popup = B(top, P_HasExpand)
                ? OpenTop(w, top, known, before, steps, path[0], out _, out _)
                : OpenSub(top, w.Pid, known, steps, path[0], out _, before.Select(x => x.H).ToHashSet(), out _);
            start = 1;
            if (popup == null)
            {
                // WPF/UIA menus: no #32768 window; the items hang as UIA children under the expanded menu item
                var wr = UiaMenuPath(w, top, path, steps, before, verifyMs, t0, a, ev);
                if (wr != null) return wr;
                CloseMenus(w);
                throw new ToolError("menu_not_opened", "Menu \"" + path[0] + "\" did not open",
                    new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) });
            }
        }

        // The window right before the command
        bool autoWait = a["verify_ms"] == null, win32Menu = false;
        string sig0 = null;
        long evSeq0 = 0;
        void fire(bool win32)
        {
            win32Menu = win32;
            sig0 = MenuSignature(w, before, win32);
            evSeq0 = ev?.Seq ?? 0;
            menuFired = true;
        }
        IUIAutomationElement parentItem = null;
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
                            ["available"] = new JsonArray(entries.Where(x => !x.Separator).Select(x => (JsonNode)(Decide.MenuText(x.Text.Split('\t')[0]) + (x.Disabled ? " (disabled)" : "") + (x.Sub ? " >" : ""))).ToArray()),
                            ["steps"] = steps,
                        });
                }
                var en = cands[0];
                var label = Decide.MenuText(en.Text.Split('\t')[0]);
                if (en.Disabled)
                {
                    CloseMenus(w);
                    throw new ToolError("disabled", "Menu item \"" + label + "\" is disabled", new JsonObject { ["steps"] = steps });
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
                    steps.Add(label + ": MN_SELECTITEM(" + en.Pos + ") + VK_RIGHT (submenu)");
                    var sp = WaitPopup(w.Pid, known, 2000);
                    if (sp == null) { CloseMenus(w); throw new ToolError("menu_not_opened", "Submenu \"" + label + "\" did not open", new JsonObject { ["steps"] = steps }); }
                    return PopupListing(w, sp, steps, a, t0);
                }
                var vk = (IntPtr)(last ? 0x0D : 0x27);
                if (last) fire(true);
                Native.PostMessage(popup.H, 0x0100, vk, IntPtr.Zero);
                Native.PostMessage(popup.H, 0x0101, vk, (IntPtr)unchecked((int)0xC0000001));
                steps.Add(label + ": MN_SELECTITEM(" + en.Pos + ") + " + (last ? "VK_RETURN" : "VK_RIGHT"));
                if (!last)
                {
                    if (!en.Sub) { CloseMenus(w); throw new ToolError("bad_args", "\"" + label + "\" has no submenu", new JsonObject { ["steps"] = steps }); }
                    popup = WaitPopup(w.Pid, known, 2000);
                    if (popup == null) { CloseMenus(w); throw new ToolError("menu_not_opened", "Submenu \"" + label + "\" did not open", new JsonObject { ["steps"] = steps, ["blocking_windows"] = Blocking(w, true) }); }
                }
                continue;
            }
            // Path 2: UIA (e.g. menus without HMENU)
            var items = MenuItems(popup.H);
            // WinForms: the window of a submenu shows no entries of its own, they are children of the entry that opened it
            if (items.Count == 0 && parentItem != null && !popup.IsMenu) items = SubItems(parentItem);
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
                // A classic popup (#32768) shows a submenu with ExpandCollapse: an entry without it is a command and would run
                // through OpenSub's Invoke fallback, so refuse it. XAML popups (Windows 11 context menu, WinUI) open real
                // submenus ("Open with", "Show more options") only through Invoke, so there an entry cannot be told apart
                // beforehand: it is invoked, and if no submenu opens the error says that it ran.
                bool hasExpand = B(it.e, P_HasExpand);
                if (!hasExpand && popup.Cls == "#32768")
                {
                    CloseMenus(w);
                    throw new ToolError("bad_args", "Menu item \"" + it.name + "\" is a command, not a submenu, but the path continues after it; nothing was executed",
                        new JsonObject { ["steps"] = steps });
                }
                parentItem = it.e;
                popup = OpenSub(it.e, w.Pid, known, steps, it.name, out bool invoked);
                if (popup == null)
                {
                    CloseMenus(w);
                    var ex = new JsonObject { ["steps"] = steps };
                    if (invoked) ex["invoked"] = true;
                    throw new ToolError("menu_not_opened", "Submenu \"" + it.name + "\" did not open" +
                        (invoked ? "; the entry was invoked, so if it is a command it has run (the path continues after a command?)" : ""), ex);
                }
            }
            else
            {
                fire(popup.IsMenu);
                bool wf = IsWinFormsMenu(popup);
                var m = DoInvoke(it.e, null);
                steps.Add(it.name + ": " + m);
                // The path ends at a submenu: WinForms entries do not show that beforehand (no ExpandCollapse). A command closes
                // the menu, a submenu opens another one: list its entries like for #32768.
                for (var sd = new Deadline(600); wf && !sd.Over; Thread.Sleep(50))
                {
                    var open = Popups(w.Pid);
                    if (open.Count == 0) break;
                    if (open.FirstOrDefault(x => !known.Contains(x.H)) is { } sub) return PopupListing(w, sub, steps, a, t0, it.e);
                }
            }
        }
        var v = MenuEffect(w, before, kids0, sig0, () => MenuSignature(w, before, win32Menu), ev, evSeq0, verifyMs, autoWait, steps, out bool busy);
        // The command ran, but a menu window is still shown (real case: a configuration program opened, an empty popup of the caller stayed
        // visible): it is a leftover, close it.
        bool menuOpen = Popups(w.Pid).Count > 0;
        if (menuOpen)
        {
            CloseMenus(w);
            var cd2 = new Deadline(800);
            while ((menuOpen = Popups(w.Pid).Count > 0) && !cd2.Over) Thread.Sleep(50);
            steps.Add("closed leftover menu window");
        }
        var res = new JsonObject
        {
            ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = v.Effect,
            ["menu_open"] = menuOpen, ["ms"] = t0.ElapsedMilliseconds,
        };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened.Where(x => !x.IsMenu), 8);
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => !x.IsMenu).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
        if (v.Effect == "unchanged" && !menuOpen) res["effect"] = "menu_closed";
        if (busy && v.Effect is "changed" or "unchanged") res["hint"] = MenuBusyHint;
        HiddenOpened(before, res, v.AllOpened);
        return res;
    }

    const string MenuBusyHint = "The menu owner is still busy. Check for a delayed window before repeating the command.";

    /// Content of the window, to compare before and after a menu command. Null when that takes too long: then only windows and
    /// processes count. The management console never answers in time (its lists take a second), so it is not even asked.
    /// The open menu itself is left out: its entries, the button that opened it (RidKey), and windows that were not there before,
    /// because UI Automation shows the popup of a WPF menu as an element below the window it belongs to.
    static string MenuSignature(Win w, List<Win> before, bool win32Menu, string button = null)
    {
        bool ofMenu(IUIAutomationElement e) => Decide.ChangesWithMenu(Role(e), win32Menu)
            || NativeHwnd(e) is var h && h != IntPtr.Zero && h != w.H && Native.GetAncestor(h, 2 /* GA_ROOT */) == h && !before.Any(x => x.H == h);
        return w.Cls != "MMCMainFrame" && Native.Responsive(w.H, 100)
            && Signature(w.H, ms: Decide.MenuLookMs, excludeRid: button, leaveOut: ofMenu) is { } s && s.StartsWith("C\n") ? s : null;
    }

    /// What the chosen menu command did: a window opened or closed, another program started, the window itself changed (only
    /// with sig0), or "unchanged" when none of that happened. quietMs after the menu closed, because dialogs of slow programs
    /// appear late; up to 12 s while the program does not answer: a menu that is gone does not mean that the command has
    /// returned. The command is never repeated. busy: the program had not answered by the end. autoWait: a change of the window
    /// itself ends the wait; with an explicit verify_ms the caller wants to know about late windows, so it is only reported.
    static Verify MenuEffect(Win w, List<Win> before, HashSet<int> kids0, string sig0, Func<string> look, WinEvents.Watch ev, long evSeq0,
                             int verifyMs, bool autoWait, JsonArray steps, out bool busy)
    {
        int quietMs = autoWait ? Decide.MenuQuietMs : Math.Max(700, verifyMs - 300);
        bool waiting = false, settled = false;
        var closedSince = new Stopwatch();
        void wait() { if (!waiting) steps.Add("waiting for busy menu owner"); waiting = true; }
        bool? quiet()
        {
            if (Popups(w.Pid).Count > 0) { closedSince.Reset(); return false; }
            if (!closedSince.IsRunning) closedSince.Start();
            if (closedSince.ElapsedMilliseconds <= quietMs) return false;
            if (autoWait && !Native.Responsive(w.H, 100)) { wait(); return false; }
            if (!waiting) return settled = true;
            // it answers again: a dialog can start pumping messages during the probe, look at the windows once more
            waiting = false;
            quietMs = 250;
            closedSince.Restart();
            return false;
        }
        // drop-downs of WinForms menus are still visible while the command starts and must not count as new dialogs
        bool previous = winFormsMenus;
        winFormsMenus = true;
        try
        {
            var watch = Stopwatch.StartNew();
            Verify watchFor(int ms) => WaitEffect(w, before, ms, quiet, autoWait ? sig0 : null, ev: ev, evSeq0: evSeq0, look: look);
            var v = watchFor(Math.Max(verifyMs, quietMs + 300));
            bool changed = v.Effect == "changed" && !settled;
            if (v.Effect is "changed" or "unchanged" && autoWait && !settled)
            {
                if (Popups(w.Pid).Count == 0 && !Native.Responsive(w.H, 100)) wait();
                int left = 12000 - (int)watch.ElapsedMilliseconds;
                if (waiting && left > 0)
                {
                    v = watchFor(left);
                    changed |= v.Effect == "changed" && !settled;
                }
            }
            if (v.Effect is "changed" or "unchanged")
            {
                changed |= !autoWait && Decide.SignatureDiffers(sig0, look());
                v.Effect = changed ? "changed" : "unchanged";
                if (StartedProgram(w, kids0, Math.Max(verifyMs, 12000), out var exes) is { } started)
                {
                    v = started;
                    steps.Add("started " + string.Join(", ", exes));
                }
            }
            // the change can be seen just before quiet() notices that the program answers again
            busy = waiting && !(v.Effect == "changed" && Native.Responsive(w.H, 100));
            return v;
        }
        finally { winFormsMenus = previous; }
    }

    /// Menu path via UIA children (WPF): expand the menu item, find the next entry under it, Invoke the last one.
    static JsonObject UiaMenuPath(Win w, IUIAutomationElement top, List<string> path, JsonArray steps, List<Win> before,
                                  int verifyMs, Stopwatch t0, JsonObject a, WinEvents.Watch ev)
    {
        var cur = top;
        var bh = before.Select(x => x.H).ToHashSet();
        var kids0 = Native.ChildProcesses(w.Pid).Select(x => x.pid).ToHashSet();
        string sig0 = null, button = RidKey(top);
        long evSeq0 = 0;
        for (int i = 1; i < path.Count; i++)
        {
            IUIAutomationElement next = null;
            var dl = new Deadline(2500);
            while (next == null && !dl.Over)
            {
                bool item(IUIAutomationElement x) => Role(x) == "MenuItem" || Role(x) == "Button" || Role(x) == "Hyperlink";
                var cands = Walk(Cached(cur, crSearch), 200, 4, 100, 0, new Deadline(800), out _, cache: crSearch).Skip(1).Select(n => n.E).ToList();
                next = cands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)) == Wins.Norm(path[i]))
                    ?? cands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)).StartsWith(Wins.Norm(path[i])));
                if (next == null)
                {
                    // WPF/WinForms popups can appear as separate top-level windows of the same process (not #32768)
                    var pcands = new List<IUIAutomationElement>();
                    foreach (var pw in Wins.ForPid(w.Pid).Where(x => !bh.Contains(x.H)))
                        try { pcands.AddRange(Walk(auto.ElementFromHandleBuildCache(pw.H, crSearch), 300, 12, 100, 0, new Deadline(1500), out _, cache: crSearch).Select(n => n.E)); } catch { }
                    next = pcands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)) == Wins.Norm(path[i]))
                        ?? pcands.FirstOrDefault(x => item(x) && Wins.Norm(S(x, P_Name)).StartsWith(Wins.Norm(path[i])));
                }
                if (next != null) next = Cached(next);
                else Thread.Sleep(Decide.FastPollMs(dl.Ms));
            }
            if (next == null)
            {
                // Entries were there, only the wanted one is missing (WinForms drop-down, real case 26.11.2026): say so
                // with the entries instead of "menu_not_opened"
                var names = new List<string>();
                try
                {
                    foreach (var pw in Wins.ForPid(w.Pid).Where(x => !bh.Contains(x.H)))
                        names.AddRange(Walk(auto.ElementFromHandleBuildCache(pw.H, crSearch), 300, 12, 100, 0, new Deadline(1000), out _, cache: crSearch)
                            .Where(n => Role(n.E) == "MenuItem").Select(n => S(n.E, P_Name)));
                    if (names.Count == 0)
                        names.AddRange(Walk(Cached(cur, crSearch), 200, 4, 100, 0, new Deadline(800), out _, cache: crSearch).Skip(1).Where(n => Role(n.E) == "MenuItem").Select(n => S(n.E, P_Name)));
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
            else
            {
                sig0 = MenuSignature(w, before, false, button);
                evSeq0 = ev?.Seq ?? 0;
                menuFired = true;
                steps.Add(S(next, P_Name) + ": " + DoInvoke(next, null) + " (UIA)");
            }
        }
        var v = MenuEffect(w, before, kids0, sig0, () => MenuSignature(w, before, false, button), ev, evSeq0, verifyMs, a["verify_ms"] == null, steps, out bool busy);
        var res = new JsonObject { ["path"] = a["path"].DeepClone(), ["steps"] = steps, ["effect"] = v.Effect, ["ms"] = t0.ElapsedMilliseconds };
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened.Where(x => !x.IsMenu), 8);
        if (busy && v.Effect is "changed" or "unchanged") res["hint"] = MenuBusyHint;
        HiddenOpened(before, res, v.AllOpened);
        return res;
    }

    /// Open a menu of the Win32 menu bar natively (WM_SYSCOMMAND SC_KEYMENU): with the mnemonic like Alt+letter, without a
    /// unique one like Alt, arrow keys. Null: no Win32 menu bar, name not unique, disabled, or not opened (then the UIA path runs).
    static Win NativeBarOpen(Win w, string name, HashSet<IntPtr> known, JsonArray steps)
    {
        var bar = Native.MenuBar(w.H);
        if (bar == null) return null;
        var texts = bar.Select(x => x.Text).ToList();
        int bi = Decide.BarMenuByName(texts, name);
        if (bi < 0 || !bar[bi].Popup || bar[bi].Disabled) return null;
        bool byLetter = Decide.BarMenuByMnemonic(texts, name) == bi;
        if (byLetter)
        {
            var m = Decide.Mnemonic(bar[bi].Text);
            Native.OpenBarMenu(w.H, m);
            steps.Add(name + ": SC_KEYMENU('" + m + "')");
        }
        else
        {
            // A menu without its own letter went through UIA, which failed on 32-bit MFC programs (element_gone, or the
            // menu did not open at all) while the menus with a letter opened every time.
            bool sent = Native.OpenBarMenuAt(w.H, bar[bi].Pos, 1000);
            steps.Add(name + ": SC_KEYMENU + arrow keys to entry " + bar[bi].Pos + (sent ? "" : " (no menu mode)"));
        }
        var p = WaitPopup(w.Pid, known, 1500);
        // an unknown menu is only trusted after the letter, which Windows resolved itself
        if (p != null && (Native.IsBarPopup(w.H, bar[bi].Pos, p.H) ?? byLetter)) return p;
        CloseMenus(w);
        steps.Add(name + (p == null ? ": no popup, UIA path" : ": another menu opened, closed, UIA path"));
        return null;
    }

    /// Entries of an open popup as the result of a menu call (path ends at a menu); closes it unless keep_open.
    static JsonObject PopupListing(Win w, Win p1, JsonArray steps, JsonObject a, Stopwatch t0, IUIAutomationElement parent = null)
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
        {
            var l = MenuItems(p1.H);
            if (l.Count == 0 && parent != null) l = SubItems(parent);
            foreach (var it in l) items.Add(new JsonObject { ["name"] = it.name, ["enabled"] = it.enabled });
        }
        bool keep = a.Bool("keep_open", false);
        if (!keep) { CloseMenus(w); steps.Add("closed again (keep_open:false)"); }
        var path = (a["path"] as JsonArray)?.Select(x => "\"" + Decide.ArgText(x) + "\"") ?? Enumerable.Empty<string>();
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
    static Win OpenTop(Win w, IUIAutomationElement top, HashSet<IntPtr> known, List<Win> before, JsonArray steps, string name, out bool invoked, out bool uiaOpened)
    {
        var beforeSet = before.Select(x => x.H).ToHashSet();
        var p = OpenSub(top, w.Pid, known, steps, name, out invoked, beforeSet, out uiaOpened);
        if (p != null || uiaOpened) return p;
        CloseMenus(w);
        Thread.Sleep(300);
        steps.Add(name + ": second attempt");
        p = OpenSub(Cached(top), w.Pid, known, steps, name, out var inv2, beforeSet, out uiaOpened);
        invoked |= inv2;
        return p;
    }

    static Win OpenSub(IUIAutomationElement item, int pid, HashSet<IntPtr> known, JsonArray steps, string name) =>
        OpenSub(item, pid, known, steps, name, out _, null, out _);

    static Win OpenSub(IUIAutomationElement item, int pid, HashSet<IntPtr> known, JsonArray steps, string name, out bool invoked) =>
        OpenSub(item, pid, known, steps, name, out invoked, null, out _);

    static Win WaitPopupOrUia(IUIAutomationElement item, int pid, HashSet<IntPtr> known, HashSet<IntPtr> beforeWins,
                              IUIAutomationExpandCollapsePattern ep, int ms, out bool uiaOpened)
    {
        uiaOpened = false;
        var dl = new Deadline(ms);
        using var ev = ep == null ? null : WinEvents.WatchProcess(pid);
        while (!dl.Over)
        {
            var p = Popups(pid).FirstOrDefault(x => !known.Contains(x.H));
            if (p != null) { Thread.Sleep(30); return p; }
            // WPF and WinForms MenuStrip drop-downs open via UIA (not #32768): once UIA MenuItem children or a new
            // non-#32768 process window appear, hand off to UiaMenuPath immediately instead of burning 1.5-6 s waiting.
            if (beforeWins != null && dl.Ms >= 60)
            {
                try
                {
                    if (ep == null || (int)ep.CurrentExpandCollapseState == 1 /* Expanded */)
                    {
                        bool hasChild = walker.GetFirstChildElementBuildCache(item, crSearch) is { } fc && Role(fc) is "MenuItem" or "Menu" or "Button";
                        bool hasNewWin = !hasChild && Wins.ForPid(pid).Any(x => !beforeWins.Contains(x.H) && !known.Contains(x.H));
                        if (hasChild || hasNewWin) { uiaOpened = true; return null; }
                    }
                    // Expand did nothing (command bar of the management console in the background): still collapsed, and the
                    // program answers but has been silent since. The caller goes on with Invoke.
                    else if (ev?.Hooked == true && Decide.QuietEnough(dl.Ms, ev.SinceLastMs, WinEvents.SinceWindowMs, Decide.NoMenuQuietMs)) return null;
                }
                catch { }
            }
            Thread.Sleep(Decide.FastPollMs(dl.Ms));
        }
        return null;
    }

    static Win OpenSub(IUIAutomationElement item, int pid, HashSet<IntPtr> known, JsonArray steps, string name, out bool invoked,
                       HashSet<IntPtr> beforeWins, out bool uiaOpened)
    {
        invoked = false;
        uiaOpened = false;
        var ep = Pat<IUIAutomationExpandCollapsePattern>(item, PT_Expand);
        if (ep != null)
        {
            try { Fire(() => ep.Expand()); steps.Add(name + ": Expand"); }
            catch (Exception ex) { steps.Add(name + ": Expand " + ex.GetType().Name); }
            var p = WaitPopupOrUia(item, pid, known, beforeWins, ep, 1500, out uiaOpened);
            if (p != null || uiaOpened) return p;
        }
        invoked = true;
        try { var m = DoInvoke(item, null); steps.Add(name + ": " + m); }
        catch (Exception ex) { steps.Add(name + ": Invoke " + ex.GetType().Name); return null; }
        return WaitPopupOrUia(item, pid, known, beforeWins, null, 1500, out uiaOpened);
    }

    const string SystemMenuStep = "system menu of the window opened instead, closed";

    /// A tree or list sends WM_CONTEXTMENU after a posted right click with the client point of the click as screen point.
    /// If that point lies on the title bar, the frame opens its system menu (Restore, Move ... Close), and the caller was
    /// told that its entry is missing there (real case 22.12.2026: tree in a maximized window). Closed, null = go on.
    static Win NotSystemMenu(Win w, Win popup, JsonArray steps)
    {
        if (popup == null || !popup.IsMenu || Native.MenuEntries(popup.H) is not { } en || !Decide.IsSystemMenu(en.Select(x => x.Id))) return popup;
        CloseMenus(w);
        steps.Add(SystemMenuStep);
        return null;
    }

    /// The system menu is the right menu for this element: it is the title bar or lies on it (self-drawn captions).
    static bool OwnsSystemMenu(Win w, IUIAutomationElement e)
    {
        long hit = 0;
        if (Get(Cached(e), P_Rect) is double[] r && r.Length == 4 && r[2] > 0)
        {
            int x = (int)(r[0] + r[2] / 2), y = (int)(r[1] + r[3] / 2);
            if (Native.TrySend(w.H, 0x0084 /* WM_NCHITTEST */, 0, ((y & 0xFFFF) << 16) | (x & 0xFFFF), 500, out var h)) hit = (long)h;
        }
        return Decide.OwnsSystemMenu(Role(e), hit);
    }

    static ToolError NoContextMenu(string msg, Win w, JsonArray steps, JsonObject target)
    {
        var x = new JsonObject { ["steps"] = steps };
        if (target != null) x["target"] = target;
        x["blocking_windows"] = Blocking(w, true);
        if (steps.Any(s => (string)s == SystemMenuStep))
        {
            x["system_menu"] = true;
            x["hint"] = "only the system menu of the window (Restore, Move, Close) opened; it was closed, nothing was executed. The program has no " +
                        "context menu here, or opens it only under the real mouse pointer: use its menu bar, or right_click with delivery_mode foreground";
        }
        return new ToolError("menu_not_opened", msg, x);
    }

    static Win OpenContext(Win w, IUIAutomationElement e, HashSet<IntPtr> known, JsonArray steps, string how = null)
    {
        bool own = OwnsSystemMenu(w, e);
        Win wait(int ms) { var p = WaitPopup(w.Pid, known, ms); return own ? p : NotSystemMenu(w, p, steps); }
        var sentContextTo = IntPtr.Zero;   // WinForms list view that already got WM_CONTEXTMENU below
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
            var p0 = wait(1500);
            if (p0 != null) return p0;
            if (RightClick(e, steps) && wait(2500) is Win rc) return rc;
        }
        // WinForms: the menu opens without selecting the row, its command would then act on the row selected before (or none).
        // A text cell is not selectable itself, its row is.
        if (Native.Class(NativeAncestor(e)).StartsWith("WindowsForms10.", StringComparison.Ordinal) && RowOf(e) is { } row)
        {
            if (!SelectOnly(row))
                throw new ToolError("menu_not_opened", "The row could not be selected as the only one; its menu could act on other rows. Nothing was opened or executed",
                    new JsonObject { ["steps"] = steps });
            steps.Add("Select row");
            // a WinForms list view ignores ShowContextMenu on its rows (3 s lost waiting); like Shift+F10 it opens the
            // menu of the selected row at once
            var lv = NativeAncestor(row);
            if (lv != IntPtr.Zero && Decide.IsListViewClass(Native.Class(lv)))
            {
                sentContextTo = lv;
                Native.PostMessage(lv, Native.WM_CONTEXTMENU, lv, (IntPtr)(-1));
                steps.Add("WM_CONTEXTMENU (-1,-1) to " + Native.Class(lv));
                if (wait(1500) is Win lp) return lp;
            }
        }
        try
        {
            var e3 = (IUIAutomationElement3)e;
            Fire(() => e3.ShowContextMenu());
            steps.Add("ShowContextMenu");
            var p = wait(3000);
            if (p != null) return p;
        }
        catch (Exception ex) when (ex is ToolError || ex is InvalidOperationException) { steps.Add("ShowContextMenu: " + ex.Message); }
        catch (InvalidCastException) { steps.Add("ShowContextMenu not available"); }
        // Fallback: select the element, then WM_CONTEXTMENU with (-1,-1) = "via keyboard" to the control
        if (B(e, P_HasSelItem)) { try { var sp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem); Fire(() => sp.Select()); Thread.Sleep(150); steps.Add("Select"); } catch { } }
        var h = NativeAncestor(e);
        if (h == IntPtr.Zero) return null;
        Win p2 = null;
        if (h != sentContextTo)   // a list view that ignored it above gets no second try
        {
            Native.PostMessage(h, Native.WM_CONTEXTMENU, h, (IntPtr)(-1));
            steps.Add("WM_CONTEXTMENU to " + Native.Class(h));
            p2 = wait(2000);
        }
        if (p2 != null || nm != null) return p2;   // tree/list rows had the right click already
        return RightClick(e, steps) ? wait(2500) : null;
    }

    /// The list, table or tree row an element is, or is a cell of (up to 3 levels up). Null: not part of a row.
    static IUIAutomationElement RowOf(IUIAutomationElement e)
    {
        var x = e;
        IUIAutomationElement row = null, below = null;
        for (int i = 0; i < 5 && x != null; i++, x = walker.GetParentElement(x))
        {
            var c = Cached(x);
            var r = Role(c);
            if (r is "ListItem" or "TreeItem") return c;
            if (r == "DataItem") row = c;   // a cell can be a DataItem as well: keep the outermost
            // rows of some tables have another role (Custom): the child of the table is the row, except its header
            else if (r is "List" or "Tree" or "Table" or "DataGrid") return row ?? (below != null && Role(below) != "Header" ? below : null);
            else if (r == "Window") break;
            below = c;
        }
        return row;
    }

    /// Select a row and confirm that it is the only selected one: with more rows selected the command would act on all of them.
    static bool SelectOnly(IUIAutomationElement row)
    {
        try
        {
            if (Pat<IUIAutomationSelectionItemPattern>(row, PT_SelItem) is not { } sp) return false;
            Fire(() => sp.Select());   // also when it is selected already: removes the others
            for (var dl = new Deadline(3000); !dl.Over; Thread.Sleep(60))
            {
                if (sp.CurrentIsSelected == 0) continue;
                // polled every 60 ms: release the per-round wrappers at once instead of leaving them to the finalizer
                using var box = sp.CurrentSelectionContainer;
                using var all = box?.GetCurrentPattern(10001 /* Selection */) as IUIAutomationSelectionPattern;
                if (all == null) return true;
                using var rows = all.GetCurrentSelection();
                if (rows == null) continue;
                if (rows.Length == 1) { using var only = rows.GetElement(0); if (auto.CompareElements(only, row) != 0) return true; }
                // Newer WinForms accessibility: Select adds the row to the selection instead of replacing it. In a list
                // RemoveFromSelection does nothing either: clear the selection of the list itself, then select the row again.
                var lv = NativeAncestor(row);
                if (Native.Class(lv).StartsWith("WindowsForms10.SysListView32.", StringComparison.Ordinal))
                {
                    if (!Native.ListViewSetState(lv, -1, 0, 0x2 /* LVIS_SELECTED */)) return false;
                    Fire(() => sp.Select());
                    continue;
                }
                for (int i = 0; i < rows.Length && !dl.Over; i++)
                    if (rows.GetElement(i) is { } other && auto.CompareElements(other, row) == 0
                        && Pat<IUIAutomationSelectionItemPattern>(other, PT_SelItem) is { } op) Fire(() => op.RemoveFromSelection());
            }
        }
        catch (Exception ex) when (ex is COMException or ToolError or InvalidOperationException or UnauthorizedAccessException or ArgumentException) { }
        return false;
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
        // A row can be wider than its control (scrolled list): the point must lie in the visible part
        double x1 = r[0], x2 = r[0] + r[2], y1 = r[1], y2 = r[1] + r[3];
        if (Native.GetWindowRect(ctl, out var cw))
        {
            double a1 = Math.Max(x1, cw.Left), a2 = Math.Min(x2, cw.Right), b1 = Math.Max(y1, cw.Top), b2 = Math.Min(y2, cw.Bottom);
            if (a2 <= a1 || b2 <= b1) return null;
            (x1, x2, y1, y2) = (a1, a2, b1, b2);
        }
        return (ctl, Native.ClientPoint(ctl, (int)((x1 + x2) / 2), (int)((y1 + y2) / 2)));
    }

    /// Right click on the element in the background (button down/up posted to its control): programs that open the
    /// context menu only on NM_RCLICK or WM_RBUTTONUP (real case 27.11.2026: alarm list, neither WM_CONTEXTMENU nor
    /// ShowContextMenu worked). Opening a context menu executes nothing.
    static bool RightClick(IUIAutomationElement e, JsonArray steps)
    {
        if (RowPoint(e) is not (IntPtr ctl, Native.POINT cp)) return false;
        Native.PostClick(ctl, cp, true);
        steps.Add("right click (" + cp.X + "," + cp.Y + ") to " + Native.Class(ctl));
        return true;
    }
}

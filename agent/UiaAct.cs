using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Tool: act (part of the static partial class Uia, see Uia.cs)
static partial class Uia
{
    // ------------------------------------------------------------ Tool: act

    /// Core act actions (extensions must not override them)
    public static readonly HashSet<string> CoreActions = new()
    {
        "invoke", "toggle", "set_toggle", "expand", "collapse", "select", "click", "double_click", "right_click",
        "drag", "scroll", "move", "key", "set_value", "type", "nudge", "focus", "scroll_into_view",
    };

    /// act type on a console window without target: the text goes into the console input buffer of the program in the
    /// console (Windows Terminal tab or classic console window), like typing at the keyboard.
    static JsonObject ConsoleType(Win w, JsonObject a)
    {
        var t0 = Stopwatch.StartNew();
        var text = a.Str("text") ?? throw new ToolError("bad_args", "text missing");
        bool secret = a.Bool("secret", false);
        List<(int pid, string exe)> cands;
        if (w.Cls == "ConsoleWindowClass") cands = new() { (w.Pid, w.Proc) };   // conhost window: the thread belongs to the client
        else
        {
            // children of the terminal (started from it) and programs handed to it by their conhost (started elsewhere,
            // e.g. by launch or a setup): console programs of the session without a classic console window of their own
            var own = Wins.All().Where(x => x.Cls == "ConsoleWindowClass").Select(x => x.Pid).ToHashSet();
            cands = Native.ChildProcesses(w.Pid).Where(c => !Decide.IsConsoleHostProcess(c.exe))
                .Concat(Native.ConsoleClientsInSession(w.Pid).Where(c => !own.Contains(c.pid)))
                .GroupBy(c => c.pid).Select(g => g.First()).ToList();
            // processes on the same console host share one input buffer: one candidate per host (an allowed one, the last)
            cands = cands.GroupBy(c => Native.ConsoleHost(c.pid))
                .Select(g => g.Where(c => Config.AllowedPid(c.pid, Native.ProcName(c.pid, out _, out var im), im)).DefaultIfEmpty(g.Last()).Last())
                .ToList();
        }
        int? want = a["pid"] != null ? a.Int("pid", 0) : null;
        // several consoles without pid: input only ever goes to allowed programs, so a single allowed one is the target
        if (want == null && cands.Count > 1)
        {
            var ok = cands.Where(c => Config.AllowedPid(c.pid, Native.ProcName(c.pid, out _, out var im), im)).ToList();
            if (ok.Count == 1) want = ok[0].pid;
        }
        var (pid, err) = Decide.PickConsoleClient(cands, want);
        var list = new JsonArray(cands.Select(c => (JsonNode)new JsonObject { ["pid"] = c.pid, ["process"] = c.exe }).ToArray());
        if (err == "no_client") throw new ToolError("no_client", "No program found in this console window", new JsonObject { ["candidates"] = list });
        if (err == "ambiguous") throw new ToolError("ambiguous", "Several programs run in this terminal (tabs): pass pid", new JsonObject { ["candidates"] = list });
        if (err == "bad_pid") throw new ToolError("bad_args", "pid is not a program of this console window", new JsonObject { ["candidates"] = list });
        var proc = Native.ProcName(pid, out _, out var image);
        if (!Config.AllowedPid(pid, proc, image))
            throw new ToolError("not_allowed", "Program in the console is not in the allowlist: " + proc, new JsonObject { ["pid"] = pid, ["process"] = proc });
        var chars = TextInput.Chars(text).ToList();
        var screen = Native.ConsoleWrite(pid, chars, !secret, out var n);
        var res = new JsonObject
        {
            ["action"] = "type", ["effect"] = "typed_console", ["method"] = "WriteConsoleInput", ["pid"] = pid, ["process"] = proc,
            ["chars"] = n, ["verified"] = false, ["ms"] = t0.ElapsedMilliseconds,
        };
        if (screen != null) res["console_tail"] = new JsonArray(Decide.ConsoleTail(screen, 15).Select(l => (JsonNode)l).ToArray());
        return res;
    }

    public static JsonObject Act(JsonObject a)
    {
        var verifyMode = Decide.ParseVerifyArg(a.Str("verify"), Decide.ArgBool(a["verify"]))
            ?? throw new ToolError("bad_args", "verify: full | fast | events | none (or true = full, false = none)");
        var afterRead = Decide.ParseAfterRead(a.Str("after_read"));
        if (afterRead == "invalid") throw new ToolError("bad_args", "after_read: auto | diff | tree | compact | visual | auto_visual");
        var visualMode = DecideVisual.ParseVisualMode(a.Str("visual"));
        if (visualMode == "invalid") throw new ToolError("bad_args", "visual: auto | always | never");
        bool afterCompact = a.Bool("compact", false);
        (a["target"] as JsonObject)?.CheckElement();
        var w = Wins.Resolve(a["window"]);
        // UIA to this program is blocked by an earlier call that has not returned (modal dialog): dialog buttons natively
        if (PendingCall(w.Pid) && NativeInvoke(w, a, "pending_call") is JsonObject np)
        {
            if (afterRead != null) AttachAfterRead(np, w, afterRead, afterCompact, visualMode: visualMode);
            return np;
        }
        var tHung = Stopwatch.StartNew();
        while (true)
        {
            try { Guard(w); break; }
            catch (ToolError te) when (te.Code == "window_cooldown" && NativeInvoke(w, a, te.Code) is JsonObject nc) { return nc; }
            catch (ToolError te) when (te.Code is "app_hung" or "window_cooldown")
            {
                // briefly busy (writing a file after a button): wait within timeout_ms instead of failing at once
                if (!Decide.KeepWaitingHung(tHung.ElapsedMilliseconds, Math.Min(a.Int("timeout_ms", 10000), 120000)))
                {
                    if (tHung.ElapsedMilliseconds > 1000) te.Extra = new JsonObject { ["waited_hung_ms"] = tHung.ElapsedMilliseconds };
                    throw;
                }
                Thread.Sleep(500);
            }
        }
        long hungMs = tHung.ElapsedMilliseconds > 1000 ? tHung.ElapsedMilliseconds : 0;
        var action = a.Str("action") ?? throw new ToolError("bad_args", "action missing");
        // A modal box of the program is open (the window is disabled): input to the window would go nowhere or fail with
        // an unclear UIA error (real case 30.11.2026: invoke "Exit" after a checkbox had opened a confirmation gave
        // uia_error 0x80040200). Say which window has to be answered first, as menu does.
        if (action == "type" && a["target"] == null && Decide.IsConsoleClass(w.Cls)) return ConsoleType(w, a);
        Extensions.Actions.TryGetValue(action, out var ext0);
        if ((ext0?.NeedsEnabled ?? true) && Blocking(w) is JsonArray bw0)
            throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first",
                new JsonObject { ["blocking_windows"] = bw0 });
        var t0 = Stopwatch.StartNew();
        bool hasFallbackPoint = a["x"] != null && a["y"] != null;
        if (action == "key" || (action == "type" && a["target"] == null) || DecideVisual.IsDirectVisualAction(action)
            || (action == "click" && a["target"] == null && (a["x"] != null || a["y"] != null)))
            return VisualAct(w, a, action, verifyMode, afterRead, afterCompact, visualMode, t0, hungMs);

        int verifyMs = Math.Min(a.Int("verify_ms", 2500), 15000);
        // waiting for a disabled button (database generation: longer than 10 s, real case 27.11.2026) needs more than 30 s
        int tmoAct = Math.Min(a.Int("timeout_ms", 10000), 120000);
        // When the caller passed both a UIA target and fallback coordinates without an explicit timeout_ms, cap the UIA
        // search window so falling back to the visual click stays snappy on windows without readable controls.
        int searchTmo = hasFallbackPoint && a["timeout_ms"] == null ? Math.Min(tmoAct, 2000) : tmoAct;
        var dl = new Deadline(searchTmo);
        IUIAutomationElement e; string id;
        Extensions.Actions.TryGetValue(action, out var ext);
        bool needEnabled = ext?.NeedsEnabled ?? action != "read";
        bool ownMemo = scopeMemo == null;   // the within scope is searched once for the list box path and Ready
        if (ownMemo) scopeMemo = new();
        try
        {
        if (action == "select" && ListBoxSelect(w, a["target"], dl, t0) is JsonObject lbr) return lbr;
        try { e = Ready(w, a["target"] ?? throw TargetMissing(a), dl, searchTmo, needEnabled, out id); }
        catch (ToolError te) when (te.Code == "uia_timeout" && NativeInvoke(w, a, te.Code) is JsonObject nt) { return nt; }
        catch (ToolError te) when (hasFallbackPoint && DecideVisual.CanFallbackToPoint(action) && te.Code is "not_found" or "uia_timeout")
        {
            return VisualAct(w, a, action == "invoke" ? "click" : action, verifyMode, afterRead, afterCompact, visualMode, t0, hungMs,
                fallbackReason: te.Code, fallbackFromAction: action);
        }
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
        var before = verifyMode == "none" ? null : Wins.All();
        // object events of the program from before the action on: wake the effect check at once, and in verify fast end it
        // early when the program stays silent
        using var evWatch = verifyMode == "none" ? null : WinEvents.WatchProcess(w.Pid);
        // silence of the window's own process proves nothing when another process draws its content (UWP frame host,
        // WebView2), and a quiet "unchanged" must not trigger the second path of fallback:auto (double action)
        bool ownEvents = evWatch != null && evWatch.Hooked && !Native.HasForeignChild(w.H, w.Pid);
        string eventsNote = null;
        if (verifyMode == "events" && !ownEvents)
        {
            // no hook, or the content belongs to another process: listening to this one says nothing, so look instead
            verifyMode = "fast";
            eventsNote = "verify events is not available for this window (no event hook, or another process draws its content): verified as fast";
        }
        bool evMode = verifyMode == "events";
        if (evMode && a["verify_ms"] == null) verifyMs = Decide.EventsDefaultVerifyMs;
        // quiet_ms: the caller's own silence limit (0 = wait the whole verify_ms); never before fallback "auto"
        int quietMs = Decide.EffectiveQuietMs(ownEvents, verifyMode, a["quiet_ms"] == null ? null : a.Int("quiet_ms", 0),
            a["verify"] != null && !a.Bool("_auto_fast", false), a.Str("fallback"));
        var kids0 = Decide.NeedsChildProcessSnapshot(action, verifyMode, ext != null)
            ? Native.ChildProcesses(w.Pid).Select(x => x.pid).ToHashSet()
            : null;
        string method = null;
        Func<bool?> want = null;
        bool wantImmediate = verifyMode is "fast" or "events";
        string sig0 = null;
        bool unverifiable = false;
        string sigNV0 = null, value0 = null;   // set_value/type: window without values, value before
        string excl = null;                     // set_value/type: RuntimeId of the field (left out of the reaction check)
        bool win32Input = false;                // set_value/type went into a Win32 edit field (dialogs react to it)
        var fg0 = Native.GetForegroundWindow();
        var res = new JsonObject();
        (Func<string> now, string before)? near = null;   // invoke in web content: surroundings of the element
        if (hungMs > 0) res["waited_hung_ms"] = hungMs;
        if (eventsNote != null) res["verify_note"] = eventsNote;
        uint clip0 = GetClipboardSequenceNumber();
        // web content: dialogs before the action (a switch or button that asks first opens one inside the page)
        var dlg0 = Decide.UsesSignatures(verifyMode) && action is "invoke" or "toggle" or "set_toggle" ? WebDialogKeys(w) : null;
        // events of the program from here on belong to the action (verify events)
        long evSeq0 = evWatch?.Seq ?? 0;

        switch (action)
        {
            case "invoke":
                if (Decide.UsesSignatures(verifyMode))
                {
                    var covered = new HashSet<string>();
                    sig0 = Signature(w.H, ms: Decide.SigBudgetMs(verifyMode), covered: covered);
                    near = NearSignature(w, e, covered);
                }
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
                    { "on" or "true" => 1, "off" or "false" => 0, _ => throw new ToolError("bad_args", "state: on|off") };
                if (st0 == target) { res["unchanged_reason"] = "was already " + (target == 1 ? "on" : "off"); method = "none"; want = () => true; break; }
                if (BmClick(e, () => (int)tp.CurrentToggleState == target, wait: verifyMode != "none") is bool bmOk)
                {
                    method = "BM_CLICK";
                    if (bmOk) wantImmediate = true;
                }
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
                method = DoSelect(e, role, a.Str("value") ?? a.Str("text"), out want, verifyMode != "none", out bool selImm);
                if (selImm) wantImmediate = true;
                break;
            case "click":
                // Mouse messages to the window under the element's centre (Win32 buttons that ignore BN_CLICKED, custom-drawn UIs)
                if (Decide.UsesSignatures(verifyMode)) sig0 = Signature(w.H, ms: Decide.SigBudgetMs(verifyMode));
                method = DoClick(e, w, res);
                break;
            case "set_value":
            {
                var text = a.Str("text") ?? throw new ToolError("bad_args", "text missing");
                bool secret = a.Bool("secret", false) || B(e, P_Pw);
                if (secret && RidKey(e) is string sk) lock (secretFields) secretFields.Add(sk);
                var eh = Win32Edit(e);
                excl = RidKey(e);
                if (verifyMode == "full") sigNV0 = Signature(w.H, values: false, excludeRid: excl);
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
                    wantImmediate = true;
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
                if (IsComboClass(cbc) && !Native.IsDropDownList(cbh) && Native.ComboCount(cbh) is int n && n > 0)
                {
                    // Combo box with an edit field: text equal to an entry chooses the entry (CBN_SELCHANGE, like the
                    // keyboard); before 0.6.2 only the text was written and the program kept the old entry.
                    var items = Enumerable.Range(0, Math.Min(n, 2000)).Select(i => Native.ComboItem(cbh, i)).ToList();
                    int hit = Decide.ComboIndex(items, text);
                    if (hit != -1)
                    {
                        if (!secret) value0 = Native.GetText(cbh);
                        if (Native.Send(cbh, Native.CB_GETDROPPEDSTATE, 0, 0, 1000) != IntPtr.Zero) Native.Send(cbh, Native.CB_SHOWDROPDOWN, 0, 0, 2000);
                        method = ComboChoose(cbh, text, out var ci2, items, n);
                        win32Input = true;
                        res["in_list"] = true;
                        want = () => Native.ComboCurSel(cbh) == ci2;
                        break;
                    }
                    res["in_list"] = false;
                    res["items_count"] = n;
                }
                if (cbh != IntPtr.Zero && IsComboClass(cbc) && Native.IsDropDownList(cbh))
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
                    wantImmediate = true;
                    method = a.Bool("notify", true) ? SetTextNotify(eh, text) : SetText(eh, text);
                    if (!secret && Native.GetText(eh) != text) { SetText(eh, text); method += " + WM_SETTEXT (autocomplete corrected)"; }
                    if (!secret) want = () => Native.GetText(eh) == text;
                }
                else if (cbh != IntPtr.Zero && IsRichEdit(cbc)
                         && ((long)Native.GetWindowLongPtr(cbh, -16) & 0x800 /* ES_READONLY */) == 0)
                {
                    // Rich edit control: like a keystroke and read back with WM_GETTEXT. Value.SetValue set the text but
                    // activated the window, and the Value property kept the old text (RichEdit 1.0), so kraft reported
                    // "unchanged" (real case 30.11.2026).
                    if (!secret) value0 = Native.GetText(cbh);
                    win32Input = true;
                    wantImmediate = true;
                    method = a.Bool("notify", true) ? SetTextNotify(cbh, text) : SetText(cbh, text);
                    if (!secret) want = () => Decide.SameText(Native.GetText(cbh), text);
                }
                else if (cbh != IntPtr.Zero && Decide.IsReadOnlyEdit(cbc, (long)Native.GetWindowLongPtr(cbh, -16)))
                    throw new ToolError("read_only", role + " is read-only");
                else if (B(e, P_HasValue) && Pat<IUIAutomationValuePattern>(e, PT_Value) is { } vp && vp.CurrentIsReadOnly == 0)
                {
                    if (!secret) value0 = vp.CurrentValue;
                    Fire(() => vp.SetValue(text), 1000);
                    method = "Value.SetValue";
                    if (!secret) want = () => vp.CurrentValue == text;
                }
                else if (B(e, P_HasRange) && Pat<IUIAutomationRangeValuePattern>(e, PT_Range) is { } rp)
                {
                    if (rp.CurrentIsReadOnly != 0) throw new ToolError("read_only", role + " is read-only");
                    if (Decide.RangeValue(text) is not double rv)
                        throw new ToolError("bad_args", role + " expects a number using '.' as decimal separator (RangeValuePattern)");
                    var inv = System.Globalization.CultureInfo.InvariantCulture;
                    double min = rp.CurrentMinimum, max = rp.CurrentMaximum;
                    if (double.IsFinite(min) && double.IsFinite(max) && max >= min && (rv < min || rv > max))
                        throw new ToolError("bad_args", $"{role} value {rv.ToString(inv)} is outside range [{min.ToString(inv)}, {max.ToString(inv)}]");
                    double cur = rp.CurrentValue;
                    if (!secret) value0 = cur.ToString(inv);
                    if (Decide.SameRangeValue(cur, rv))
                    {
                        method = "none";
                        res["unchanged_reason"] = "value was already set";
                    }
                    else
                    {
                        Fire(() => rp.SetValue(rv), 1000);
                        method = "RangeValue.SetValue";
                    }
                    if (!secret) want = () => Decide.SameRangeValue(rp.CurrentValue, rv);
                }
                else
                {
                    if (B(e, P_HasValue) && Pat<IUIAutomationValuePattern>(e, PT_Value) is { } vpr && vpr.CurrentIsReadOnly != 0)
                        throw new ToolError("read_only", role + " is read-only");
                    if (cbh == IntPtr.Zero || !(Decide.IsEditClass(cbc) || IsRichEdit(cbc)))
                        throw new ToolError("no_pattern", role + " has no writable Value or RangeValue pattern and is not a Win32 edit field");
                    if (!secret) value0 = Native.GetText(cbh);
                    wantImmediate = true;
                    method = SetText(cbh, text);
                    if (!secret) want = () => Native.GetText(cbh) == text;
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
                var th = NativeHwnd(e);
                string tc = th != IntPtr.Zero ? Native.Class(th) : "";
                if (eh == IntPtr.Zero && th != IntPtr.Zero && IsRichEdit(tc) && !Decide.IsReadOnlyEdit(tc, (long)Native.GetWindowLongPtr(th, -16))) eh = th;
                if (eh == IntPtr.Zero)
                {
                    if (th != IntPtr.Zero && Decide.IsReadOnlyEdit(tc, (long)Native.GetWindowLongPtr(th, -16)))
                        throw new ToolError("read_only", role + " is read-only");
                    // Web content (Chromium) is not possible in the background: any focus change (UIA SetFocus, LegacyIAccessible)
                    // activates the browser window, and WM_CHAR without it is lost while the window is inactive
                    // (measured with Edge on Windows 11). Value.SetValue works in the background.
                    throw new ToolError("no_pattern", "type works only for Win32 edit fields; for web content and other fields use set_value " +
                        "(background, Value pattern)");
                }
                excl = RidKey(e);
                if (verifyMode == "full") sigNV0 = Signature(w.H, values: false, excludeRid: excl);
                win32Input = true;
                wantImmediate = true;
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
              : verifyMode == "none" ? new Verify { Effect = "sent" }
              : unverifiable ? new Verify { Effect = "unverifiable" }
              : WaitEffect(w, before, verifyMs, want, sig0, near: near, verifyMode: verifyMode, wantImmediate: wantImmediate, ev: evWatch, quietMs: quietMs, evSeq0: evSeq0);
        bool pend = res["pending_call"] != null;
        if (pend && v.Opened.Count > 0)
            lock (pendingCalls) if (pendingCalls.TryGetValue(w.Pid, out var pc)) pendingCalls[w.Pid] = (pc.call, v.Opened.Select(x => x.H).ToArray());
        if (verifyMode != "none" && v.Effect == "unchanged" && action == "invoke" && a.Str("fallback") == "auto" && !pend)
        {
            // Second path only on request: an undetected effect must not be triggered twice.
            var m2 = DoInvoke(Cached(e), method == "Invoke" ? "bm_click" : "legacy", fallbackOnly: true);
            if (m2 != null)
            {
                method += " -> " + m2;
                v = WaitEffect(w, before, verifyMs, null, sig0, verifyMode: verifyMode, ev: evWatch);
            }
        }
        if (kids0 != null && verifyMode != "none" && v.Effect is "unchanged" or "silent" or "reacted" && (action is "invoke" or "click" || ext != null))
        {
            if (StartedProgram(w, kids0, Math.Min(a.Int("late_window_ms", 12000), 30000), out var exes) is { } started)
            {
                v = started;
                res["started"] = new JsonArray(exes.Select(x => (JsonNode)x).ToArray());
            }
        }
        if (action is "invoke" or "click" || ext != null)
        {
            var ce = Decide.ClipboardEffect(v.Effect, GetClipboardSequenceNumber() != clip0);
            if (ce != v.Effect)
            {
                v.Effect = ce;
                res["hint"] = "Nothing in the window changed, but the clipboard did (kraft does not read its content). " +
                              "Another program may have written it at the same moment";
            }
        }
        // Chromium opens an untitled popup window (Chrome_WidgetWin_2) on a UIA Toggle: no dialog of the page
        bool popupsOnly = v.Effect == "window_opened" && v.Opened.Count > 0 && v.Opened.All(x => x.Cls == "Chrome_WidgetWin_2" && x.Title == "");
        if (dlg0 != null && (v.Effect is "unchanged" or "changed" or "already" || popupsOnly))
        {
            var nd = (WebDialogs(w) ?? new()).Where(d => RidKey(d) is not string k || !dlg0.Contains(k)).ToList();
            var de = Decide.WebDialogEffect(popupsOnly ? "changed" : v.Effect, nd.Count > 0);
            if (de == "dialog_opened")
            {
                v.Effect = de;
                v.Opened.Clear();
                res["dialog"] = DescribeDialog(w, nd[0]);
                res["hint"] = "A dialog opened in the page (confirmation?): answer it with act invoke on one of dialog.buttons";
            }
        }
        if (verifyMode != "none") HiddenOpened(before, res, v.AllOpened);
        if (action == "set_value" && v.Effect == "unchanged" && method == "Value.SetValue" && sigNV0 != null
            && Decide.SignatureDiffers(sigNV0, Signature(w.H, values: false, excludeRid: excl)))
        {
            // The field does not read the value back, but the window changed outside it (File Explorer's Name cell: the
            // row is rebuilt under the new name and the old element keeps the old value; kraft reported "unchanged"
            // although the file was renamed). Report the reaction, not a failure; the caller checks with read.
            v.Effect = "changed";
            res["value_check"] = "the field does not read back the new value, but the window changed: check with read";
        }
        if (Decide.CheckReaction(verifyMode) && (action == "set_value" || action == "type") && (v.Effect == "changed" || v.Effect == "unverifiable"))
        {
            // Did the window react to the input (a button enabled, text shown, ...)? Values themselves do not count.
            bool reacted = false;
            int quiet = Math.Min(quietMs, Decide.ReactQuietMs);
            for (var rd = new Deadline(Decide.ReactMs); sigNV0 != null; Thread.Sleep(100))
            {
                if (Decide.SignatureDiffers(sigNV0, Signature(w.H, values: false, excludeRid: excl))) { reacted = true; break; }
                if (rd.Over || (Decide.QuietEnough(rd.Ms, evWatch?.SinceLastMs ?? 0, WinEvents.SinceWindowMs, quiet) && Native.Responsive(w.H, 150))) break;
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
                    ? "Entry chosen and the program notified (CBN_SELCHANGE/CBN_SELENDOK), but nothing else in the window changed. Fine if nothing depends on it; otherwise check with read"
                    : "Text is in the field, but the dialog did not react (no button enabled, no text changed). " +
                      "Fine if nothing depends on it; otherwise check with read" + (action == "set_value" ? ", try action type" : "");
            }
            else if (!reacted)
                res["hint"] = "Value set; nothing else in the window changed";
        }
        // Background check: kraft never activates windows on purpose; some providers do it themselves (Chromium on SetFocus)
        if (Native.GetForegroundWindow() is var fg1 && fg1 != fg0 && fg1 != IntPtr.Zero)
            res["foreground_changed"] = Wins.TryFromHwnd(fg1) is Win fw && fw.Allowed ? (JsonNode)fw.Title : (JsonNode)true;
        long verifyDone = t0.ElapsedMilliseconds;
        res["action"] = action;
        res["method"] = method;
        res["effect"] = v.Effect;
        res["verified"] = v.Effect is not ("unchanged" or "unverifiable" or "sent" or "silent" or "reacted");
        if (v.Events >= 0) res["events"] = v.Events;
        if (verifyMode != "full") res["verify_mode"] = verifyMode;
        if (v.Quiet) res["quiet_exit"] = true;
        // List rows: what is selected in the list now (check this before an action on "the current selection")
        if (action == "select" && role == "ListItem" && ListItemHandle(e) is var (slv, _) && slv != IntPtr.Zero)
            try { res["list"] = ListState(slv); } catch { }
        res["target"] = Describe(e, id);
        if (LastOneUnconfirmed) res["target"]["unique"] = "not confirmed (search truncated by time; another match may exist)";
        if (!Decide.SkipPostTargetRefresh(verifyMode, v.Effect, pend)) try
        {
            var st = States(Cached(e));
            if (!st.ContainsKey("value") && res["target"] is JsonObject t0v) t0v.Remove("value");   // value now empty
            foreach (var kv in st) res["target"][kv.Key] = kv.Value;
        }
        catch { }
        if (IsSecret(e) && res["target"] is JsonObject tobj && tobj.ContainsKey("value")) tobj["value"] = "***";
        if (v.Opened.Count > 0) res["opened"] = Wins.Listing(v.Opened, 8);
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => x.Allowed).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
        if (v.Effect == "unchanged" && res["hint"] == null)
            res["hint"] = action == "click"
                ? "Mouse messages sent, no effect detected. Do not blindly repeat: check with read"
                : Decide.UnchangedHint(action, method, WinCtlId(e));
        if (v.Effect == "silent" && res["hint"] == null)
            res["hint"] = "No accessibility event from the program after the action: probably no effect. verify events does not read " +
                          "the window; check with read, wait or verify when it matters";
        if (v.Busy) res["busy"] = true;
        if (v.Busy)
            res["hint"] = "The program did not answer until the end of verify_ms (busy): that it raised no event says nothing. " +
                          "Check with wait or verify once it answers";
        if (v.Quiet && res["hint"] is JsonNode qh)
            res["hint"] = (string)qh + ". verify " + verifyMode + " ended early: the program stayed silent (no window or object event); " +
                          "a reaction that starts later is not seen, confirm with wait or verify when it matters";
        res["ms"] = t0.ElapsedMilliseconds;
        res["t"] = new JsonObject { ["search"] = searchMs, ["action"] = actMs - searchMs, ["verify"] = verifyDone - actMs, ["rest"] = t0.ElapsedMilliseconds - verifyDone };
        if (afterRead != null) AttachAfterRead(res, w, afterRead, afterCompact, visualMode: visualMode);
        return res;
    }

    /// Windows of processes outside the allowlist that appeared during the action (print/save dialogs of a helper
    /// program, an editor started by "Show log"): kraft cannot see or operate them, but must say that they are there.
    /// Real case 27.11.2026: a hidden "Save Print Output As" dialog, five print jobs hung for two hours and test cases
    /// were rated as failed. Only process names and counts, never titles.
    static void HiddenOpened(List<Win> before, JsonObject res, List<Win> openedHint = null)
    {
        try
        {
            List<Win> hid;
            if (openedHint != null)
                hid = openedHint.Where(x => !x.IsMenu && !x.Allowed).ToList();
            else
            {
                var b = before.Select(x => x.H).ToHashSet();
                hid = Wins.All().Where(x => !b.Contains(x.H) && !x.IsMenu && !x.Allowed).ToList();
            }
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

    /// Caption of a button as Windows keeps it, without a message: a busy program (the reason to be here) answers none.
    static string ButtonText(IntPtr h) => Native.Text(h) is { Length: > 0 } t ? t : Native.GetText(h, 300);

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
            && Decide.CommandButton(Native.Class(h), (long)Native.GetWindowLongPtr(h, -16), null))
            .Select(h => (h, text: ButtonText(h)))
            .Where(x => Decide.NativeButtonMatch(x.text, Native.GetDlgCtrlID(x.h), name, nc, aid)).ToList();
        if (hits.Count != 1) return null;
        var (b, text) = hits[0];
        var tgt = new JsonObject { ["role"] = "Button", ["name"] = Decide.MenuText(text), ["aid"] = Native.GetDlgCtrlID(b).ToString(), ["class"] = Native.Class(b) };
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
        if (v.Closed.Count > 0) res["closed"] = new JsonArray(v.Closed.Where(x => x.Allowed).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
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

    /// Win32 or WinForms edit control of an element: the element itself (Edit / WindowsForms10.EDIT.*) or the edit
    /// part of an editable combo box. Drop-down list combo boxes and read-only fields return IntPtr.Zero.
    static IntPtr Win32Edit(IUIAutomationElement e, bool singleLineOnly = true)
    {
        var h = NativeHwnd(e);
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var c = Native.Class(h);
        if (IsComboClass(c)) h = Native.Children(h).FirstOrDefault(ch => Decide.IsEditClass(Native.Class(ch)));
        else if (!Decide.IsEditClass(c)) return IntPtr.Zero;
        if (h == IntPtr.Zero) return IntPtr.Zero;
        long style = (long)Native.GetWindowLongPtr(h, -16);
        if ((style & 0x800 /* ES_READONLY */) != 0) return IntPtr.Zero;
        bool multi = (style & 0x4 /* ES_MULTILINE */) != 0;
        return singleLineOnly && multi ? IntPtr.Zero : h;
    }

    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();

    /// The program really delivers its window element and first child within ms (an error or timeout does not count).
    /// Asked again until then: a program that is still starting answers the first calls with a timeout.
    public static bool UiaReady(IntPtr h, int ms)
    {
        bool ok = false;
        var dl = new Deadline(ms);
        var t = new Thread(() =>
        {
            while (!dl.Over && Native.IsWindow(h))
            {
                try
                {
                    using var root = auto.ElementFromHandleBuildCache(h, crSearch);
                    using var first = walker.GetFirstChildElement(root);
                    Volatile.Write(ref ok, true); return;
                }
                catch (Exception) { Thread.Sleep(Decide.ReadyPollMs(dl.Ms)); }
            }
        }) { IsBackground = true };
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        t.Join(ms);
        return Volatile.Read(ref ok);
    }

    static bool IsRichEdit(string cls) => cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase);

    const int P_AriaRole = 30101;

    /// Dialog elements (role dialog/alertdialog, control type Window) in the web content of a Chromium window (Edge, Chrome, Electron apps);
    /// empty for other windows. Bounded: the search runs in the page's provider.
    static List<IUIAutomationElement> WebDialogs(Win w)
    {
        if (w.Cls != "Chrome_WidgetWin_1") return new();
        // bounded: a slow page must not slow down every click (no detection then)
        var t = Task.Run(() => WebDialogsNow(w));
        return t.Wait(1500) ? t.Result : null;
    }

    static List<IUIAutomationElement> WebDialogsNow(Win w)
    {
        var l = new List<IUIAutomationElement>();
        try
        {
            // Chromium gives dialogs the control type Window (alertdialog did not match by AriaRole on Edge 2026-12)
            // the composed conditions hold their own references to the parts
            using var window = auto.CreatePropertyCondition(P_Ctl, 50032 /* Window */);
            using var dialog = auto.CreatePropertyCondition(P_AriaRole, "dialog");
            using var alert = auto.CreatePropertyCondition(P_AriaRole, "alertdialog");
            using var aria = auto.CreateOrCondition(dialog, alert);
            using var cond = auto.CreateOrCondition(window, aria);
            foreach (var r in WebRoots(w, new Deadline(1500), 500, crSearch))
            {
                using var arr = r.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, cr);
                for (int i = 0; arr != null && i < arr.Length && l.Count < 10; i++) l.Add(arr.GetElement(i));
            }
        }
        catch (COMException) { }
        return l;
    }

    static HashSet<string> WebDialogKeys(Win w) =>
        w.Cls != "Chrome_WidgetWin_1" ? null : WebDialogs(w)?.Select(RidKey).Where(k => k != null).ToHashSet();

    /// Name, role and buttons (with IDs for act) of a dialog element in web content.
    static JsonObject DescribeDialog(Win w, IUIAutomationElement d)
    {
        var o = Describe(d, NewRef(d, (long)w.H));
        var bs = new JsonArray();
        try
        {
            using var cond = auto.CreatePropertyCondition(P_Ctl, 50000 /* Button */);
            using var arr = d.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, cr);
            for (int i = 0; arr != null && i < arr.Length && bs.Count < 8; i++)
            {
                var b = arr.GetElement(i);
                bs.Add(new JsonObject { ["id"] = NewRef(b, (long)w.H), ["name"] = S(b, P_Name) });
            }
        }
        catch (COMException) { }
        o["buttons"] = bs;
        return o;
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

    /// Left click as mouse messages to the window that contains the element's centre (UIA rectangles are physical screen
    /// pixels; the helper converts to the window's client coordinates incl. DPI). Real mouse and foreground stay untouched.
    static string DoClick(IUIAutomationElement e, Win w, JsonObject res)
    {
        if (Get(e, P_Rect) is not double[] r || r.Length != 4 || r[2] <= 0 || r[3] <= 0)
            throw new ToolError("no_rect", "Element has no screen rectangle (off screen or not visible): click needs one");
        int cx = (int)Math.Round(r[0] + r[2] / 2), cy = (int)Math.Round(r[1] + r[3] / 2);
        if (!ChainEnabled(w.H))
            throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first");
        var h = Native.ClickAtScreen(w.H, NativeHwnd(e), cx, cy, out var cp);
        res["click"] = new JsonObject { ["class"] = Native.Class(h), ["ctl_id"] = Native.GetDlgCtrlID(h), ["x"] = cp.X, ["y"] = cp.Y };
        return "WM_LBUTTONDOWN/UP(" + Native.Class(h) + ")";
    }

    static int WinCtlId(IUIAutomationElement e)
    {
        try { var h = NativeHwnd(e); return h == IntPtr.Zero ? -1 : Native.GetDlgCtrlID(h); } catch { return -1; }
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
        // Fast native path first (uses cached P_HasInvoke): avoids a live GetCurrentPattern(PT_Invoke) COM call on every Win32/WinForms button.
        if (method != "invoke" && B(e, P_HasInvoke) && h != IntPtr.Zero && Decide.CommandButton(cls, (long)Native.GetWindowLongPtr(h, -16), Role(e)))
        {
            if (!ChainEnabled(h))
                throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first",
                    Native.GetAncestor(h, 2 /* GA_ROOT */) is var rt && Wins.TryFromHwnd(rt) is Win rw && Blocking(rw) is JsonArray bw
                        ? new JsonObject { ["blocking_windows"] = bw } : null);
            // Win32 or WinForms button: exactly the message the dialog receives on a click (BN_CLICKED to the
            // parent window). Works without activation and returns immediately, even if a modal dialog follows
            // (UIA Invoke on a WinForms button blocks the program's UIA until such a dialog is closed).
            var parent = Native.GetParent(h);
            int ctl = Native.GetDlgCtrlID(h);
            Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)(ctl & 0xFFFF), h);
            return "WM_COMMAND(BN_CLICKED)";
        }
        var ip = Pat<IUIAutomationInvokePattern>(e, PT_Invoke);
        if (ip != null)
        {
            if (method != "invoke" && h != IntPtr.Zero && Decide.CommandButton(cls, (long)Native.GetWindowLongPtr(h, -16), Role(e)))
            {
                if (!ChainEnabled(h))
                    throw new ToolError("blocked", "Window is disabled, another window of the program is open (message box or dialog): answer that first",
                        Native.GetAncestor(h, 2 /* GA_ROOT */) is var rt && Wins.TryFromHwnd(rt) is Win rw && Blocking(rw) is JsonArray bw
                            ? new JsonObject { ["blocking_windows"] = bw } : null);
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
        if (B(e, P_HasExpand))
        {
            // switch like a click: Expand on an expanded element throws (web buttons with aria-expanded have no Invoke pattern)
            var xp = Pat<IUIAutomationExpandCollapsePattern>(e, PT_Expand);
            bool collapse = Decide.InvokeCollapses((int)xp.CurrentExpandCollapseState);
            Fire(() => { if (collapse) xp.Collapse(); else xp.Expand(); });
            return "ExpandCollapse." + (collapse ? "Collapse" : "Expand");
        }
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
        var rid = RuntimeId(e);
        if (rid == null || rid.Length < 4 || rid[0] != 0x2A || (uint)rid[1] != (uint)(long)tree || rid[2] != 4) return (IntPtr.Zero, IntPtr.Zero);
        long h = (uint)rid[3] | (rid.Length > 4 ? (long)(uint)rid[4] << 32 : 0);
        var item = (IntPtr)h;
        return (tree, item);
    }

    /// Win32 list (SysListView32): row index from the RuntimeId [0x2A, hwnd, 4, index] of the system UIA proxy. Only the
    /// plain class: WinForms list views have their own provider whose RuntimeId has the same shape but no row index.
    static (IntPtr lv, int index) ListItemHandle(IUIAutomationElement e)
    {
        if (Role(e) != "ListItem") return (IntPtr.Zero, -1);
        var lv = NativeAncestor(e);
        if (lv == IntPtr.Zero || Native.Class(lv) != "SysListView32") return (IntPtr.Zero, -1);
        var rid = RuntimeId(e);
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
    /// The selection mark, posted after the key, tells when the key has been handled. Until then nothing else may be tried:
    /// the key would arrive later and move the selection one row further.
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
                    Native.Send(lv, Native.LVM_SETSELECTIONMARK, 0, nb, 1000);
                    Native.PostKey(lv, vk);
                    Native.PostMessage(lv, Native.LVM_SETSELECTIONMARK, IntPtr.Zero, (IntPtr)idx);
                    bool handled() => Native.TrySend(lv, Native.LVM_GETSELECTIONMARK, 0, 0, 1000, out var mark) && (int)(long)mark == idx;
                    bool onNeighbour() => (int)(long)Native.Send(lv, Native.LVM_GETNEXTITEM, -1, 0x1 /* LVNI_FOCUSED */, 2000) == nb;
                    string km = (vk == 0x28 ? "VK_DOWN" : "VK_UP") + " from row " + nb + " (like the keyboard)";
                    bool done = Poll(() => only() || handled(), 6500);
                    if (!Poll(() => only(), 200) && onNeighbour())
                    {
                        if (!done) return km + ", not processed yet (program busy): check list.selected";
                        // The window took the key before the list got it (a WinForms window moves the focus with arrow keys)
                        Native.SendKey(lv, vk);
                        km += ", sent past the message loop";
                    }
                    if (Poll(() => only(), 200)) { Native.Send(lv, Native.LVM_ENSUREVISIBLE, idx, 0, 2000); return km; }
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
        while (true) { if (f() == true) return true; if (d.Over) return false; Thread.Sleep(Decide.FastPollMs(d.Ms)); }
    }

    /// Win32 radio button/checkbox with its own window: BM_CLICK (the control sets its state and sends
    /// BN_CLICKED to the dialog), then poll the state. UIA Select/Toggle take ~2 s there (measured 28.10.2026).
    /// Returns: null = not a Win32 button (take another path), true/false = BM_CLICK sent, state reached yes/no.
    /// After a BM_CLICK was sent, do not take a second path: a busy dialog will still process it later.
    static bool? BmClick(IUIAutomationElement e, Func<bool> done, int ms = 800, bool wait = true)
    {
        var h = NativeHwnd(e);
        if (h == IntPtr.Zero || !Decide.IsButtonClass(Native.Class(h))) return null;
        Native.PostMessage(h, Native.BM_CLICK, IntPtr.Zero, IntPtr.Zero);
        if (!wait) return true;
        var dl = new Deadline(ms);
        while (!dl.Over) { if (done()) return true; Thread.Sleep(Decide.FastPollMs(dl.Ms)); }
        return done();
    }

    static string DoSelect(IUIAutomationElement e, string role, string value, out Func<bool?> want, bool waitForState, out bool immediate)
    {
        immediate = false;
        if (role == "ComboBox" && value != null && NativeHwnd(e) is var cbw && cbw != IntPtr.Zero && IsComboClass(Native.Class(cbw)))
        {
            // Win32 combo box (no SelectionItem pattern, e.g. the NSIS language dialog): same path as set_value
            if (Native.ComboCount(cbw) > 0 && Native.Send(cbw, Native.CB_GETDROPPEDSTATE, 0, 0, 1000) != IntPtr.Zero)
                Native.Send(cbw, Native.CB_SHOWDROPDOWN, 0, 0, 2000);
            var cm = ComboChoose(cbw, value, out var cix);
            want = () => Native.ComboCurSel(cbw) == cix;
            return cm;
        }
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
        if (nm != null) { want = isSel; immediate = true; return nm; }
        if (role == "RadioButton" && B(e, P_HasSelItem))
        {
            var rp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem);
            want = () => rp.CurrentIsSelected != 0;
            if (rp.CurrentIsSelected != 0) return "none";
            if (BmClick(e, () => rp.CurrentIsSelected != 0, wait: waitForState) is bool bmOk) { immediate = bmOk; return "BM_CLICK"; }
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
                    immediate = true;
                    return "PSM_SETCURSEL(" + idx + ")";
                }
                if (idx >= 0)
                {
                    // Tab control in an ordinary dialog: TCM_SETCURFOCUS changes the tab and sends TCN_SELCHANGING and
                    // TCN_SELCHANGE to the dialog like a click (PSM_SETCURSEL only works in property sheets; real case
                    // 26.11.2026: tab highlighted, page unchanged).
                    Native.Send(tabHwnd, Native.TCM_SETCURFOCUS, idx, 0, 3000);
                    immediate = true;
                    return "TCM_SETCURFOCUS(" + idx + ")";
                }
            }
        }
        var sp = Pat<IUIAutomationSelectionItemPattern>(e, PT_SelItem) ?? throw new ToolError("no_pattern", role + " has no SelectionItem pattern");
        // WinForms list views add the row to the selection instead of replacing it (against the UIA contract): the
        // program would then see several selected rows and act on all of them
        if (role == "ListItem" && NativeAncestor(e) is var wl && wl != IntPtr.Zero
            && Native.Class(wl).StartsWith("WindowsForms10.SysListView32.", StringComparison.Ordinal) && SelectOnly(e))
        {
            want = () => sp.CurrentIsSelected != 0;
            return "SelectionItem.Select (only this row)";
        }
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
        foreach (var top in Wins.ForPid(pid))
            foreach (var cb in Native.ChildrenOfClass(top.H, "ComboBox"))
                if (Native.ComboList(cb) == h) return cb;
        return IntPtr.Zero;
    }

    /// Choose an entry of a Win32 combo box like a user selection does: CB_SETCURSEL, then CBN_SELCHANGE, CBN_SELENDOK,
    /// and CBN_CLOSEUP to the parent (WM_COMMAND). CB_SETCURSEL alone changes only the display; CBN_SELCHANGE alone misses
    /// MFC ON_CBN_SELENDOK and WinForms SelectionChangeCommitted handlers. Exact match first (case-insensitive), then exact
    /// after normalizing whitespace; no prefix match, a wrong entry is worse than an error.
    static string ComboChoose(IntPtr cb, string text, out int idx, List<string> preloadedItems = null, int preloadedCount = -1)
    {
        int n = preloadedCount >= 0 ? preloadedCount : Native.ComboCount(cb);
        var items = preloadedItems ?? Enumerable.Range(0, Math.Min(n, 2000)).Select(i => Native.ComboItem(cb, i)).ToList();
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
            for (int i = 0; i < Math.Min(items.Count, 500); i++) av.Add((JsonNode)(items[i] ?? "?"));
            throw new ToolError("not_found", "No entry \"" + text + "\" in the selection list (" + n + " entries)",
                new JsonObject { ["available"] = av, ["count"] = n, ["more"] = n > 500 ? n - 500 : null });
        }
        Native.Send(cb, Native.CB_SETCURSEL, idx, 0, 2000);
        var parent = Native.GetParent(cb);
        int id = Native.GetDlgCtrlID(cb) & 0xFFFF;
        Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)((Native.CBN_SELCHANGE << 16) | id), cb);
        Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)((Native.CBN_SELENDOK << 16) | id), cb);
        Native.PostMessage(parent, Native.WM_COMMAND, (IntPtr)((Native.CBN_CLOSEUP << 16) | id), cb);
        return "CB_SETCURSEL(" + idx + ") + CBN_SELCHANGE + CBN_SELENDOK";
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
}

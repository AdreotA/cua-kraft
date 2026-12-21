using System.Text.Json.Nodes;

namespace Kraft;

static partial class Tools
{
    public const string Instructions =
        "cua-kraft: operate Windows GUIs via UI Automation, without mouse and without focus changes. " +
        "Fast workflow: windows -> read (use compact:true for wizards/dialogs) -> batch (group all inputs + Next/OK on a page with fast:true and after_read:\"auto\") " +
        "or act/menu with after_read:\"auto\" (returns the next page or diff with fresh IDs in the same call). " +
        "Avoid taking screenshots in an action loop: use read/after_read to inspect UI state, wait (with any:[...]) instead of polling, and record for documentation images. " +
        "kraft tools only operate programs from the allowlist on the machine. Password values are never returned. " +
        "Images: screenshot (window or desktop, JPEG/PNG, physical pixels, rect + scale for conversion).";

    public static string PassInstructions => !Config.Passthrough ? " Passthrough to cua-driver is disabled on the machine." :
        " All other tools (list_windows, get_window_state, click, type_text, ...) belong to cua-driver and are forwarded there " +
        "unchanged; the kraft allowlist does NOT apply to them. Exception: desktop x/y without capture_id are always treated " +
        "as real screen pixels (even after a downscaled get_desktop_state; coordinates from such an image only with capture_id).";

    public static readonly HashSet<string> CoreNames = new() { "windows", "read", "find", "act", "menu", "wait", "verify", "batch", "close", "launch", "kill", "screenshot", "probe", "record" };
    /// Core tools and tools from agent/ext (IKraftTool)
    public static bool Own(string name) => CoreNames.Contains(name) || Extensions.Tools.ContainsKey(name);

    /// kraft tools plus those of cua-driver (on a name clash kraft wins)
    public static JsonArray ListWithUpstream(Upstream up)
    {
        var own = List();
        if (!Config.Passthrough) return own;
        var ext = up.Tools();
        if (ext == null)
        {
            Log.Write("tools/list without cua-driver: " + up.LastError);
            // make it visible where every agent looks first: the cua tools are only missing for now
            if (own.FirstOrDefault(t => (string)t["name"] == "windows") is JsonObject wt)
                wt["description"] = (string)wt["description"] + " NOTE: cua-driver is currently unreachable (" + up.LastError +
                                    "), its tools (list_windows, click, ...) are missing from this list; call tools/list again later.";
            return own;
        }
        foreach (var t in ext)
            if (t is JsonObject o && (string)o["name"] is string n && !Own(n) && !Config.PassDeny.Contains(n)) own.Add(o.DeepClone());
        return own;
    }

    static JsonObject Obj(params (string k, JsonNode v)[] p)
    {
        var o = new JsonObject();
        foreach (var (k, v) in p) o[k] = v;
        return o;
    }

    static JsonObject T(string type, string desc) => Obj(("type", type), ("description", desc));
    static JsonObject Any(string desc) => Obj(("description", desc));

    const string WinDesc = "Window: hwnd (number) or {title|title_contains|process|class|pid}";
    const string SelDesc = "Target: ID from read/find (\"e12\") or {name|name_contains|aid|role|class, index, within}";

    static JsonObject Tool(string name, string desc, JsonObject props, params string[] req) => Obj(
        ("name", name), ("description", desc),
        ("inputSchema", Obj(("type", "object"), ("properties", props), ("required", new JsonArray(req.Select(r => (JsonNode)r).ToArray())))));

    public static JsonArray List()
    {
        var l = CoreList();
        foreach (var t in Extensions.Tools.Values) l.Add(t.Schema.DeepClone());
        return l;
    }

    static JsonArray CoreList() => new()
    {
        Tool("windows", "Visible top-level windows of allowed programs (without helper windows, with popup menus, hung, dpi). Fast, no UIA.",
            Obj(("process", T("string", "only this process, e.g. mmc.exe")), ("title_contains", T("string", "Filter")))),
        Tool("read", "Read window content in one pass, bounded (elements, children per node, depth, time). Returns an indented list with IDs, roles, names, state and patterns, and a snapshot ID (see since).",
            Obj(("window", Any(WinDesc)), ("within", Any("only the subtree from this target (" + SelDesc + ")")),
                ("max_elements", T("integer", "default 400")), ("max_children", T("integer", "children per node, default 40; without it the plain Win32 windows and dialogs show up to 200")),
                ("max_depth", T("integer", "default 30")), ("offset", T("integer", "skip the first n children of the root (page through lists)")),
                ("timeout_ms", T("integer", "default 4000, max 20000")), ("rects", T("boolean", "append screen rectangles (physical pixels)")),
                ("format", T("string", "text (default) or json")),
                ("cells", T("boolean", "also walk the cells of every row of a Win32 list view whose rows are listed natively (more rows than max_children); default false: rows keep their IDs, cell texts come from the native row list")),
                ("compact", T("boolean", "omit empty layout containers (Pane, Group, Image, TitleBar) and flatten depth; keeps interactive controls, values and non-empty Text")),
                ("since", T("string", "snapshot ID from an earlier read of this window (\"s12\") or \"latest\": only the changes (+ new, ~ changed, - removed); " +
                    "unchanged and changed elements keep their IDs, new ones get new IDs, removed IDs expire. Needs the same within/offset/view/max_*/rects/compact as that read")),
                ("collect", Any("virtualized list (web pages render only the visible rows): role of the rows, e.g. \"ListItem\" or \"Button\"; scrolls the list in within " +
                    "from the first to the last row and returns all rows in order (rows, gaps). Moves the scroll position; timeout_ms max 60000")),
                ("native", T("boolean", "Win32 child windows only, without UIA (class, control ID, text, combo entries): for windows whose UIA hangs (uia_timeout); automatic while a pending_call blocks the program"))), "window"),
        Tool("find", "Find elements by selector (bounded). Returns IDs for act/menu. Input fields whose UIA name differs from the caption left of " +
            "them carry label (that caption). Non-interactive hits (e.g. Text/Image) inside a clickable or selectable control carry invokable_ancestor (flat, with ID). " +
            "Empty results for name/name_contains selectors (without aid) may include diagnostic aid_matches (exact aid match) and closest (1-2 token-similar elements of the same role).",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)), ("max", T("integer", "default 20 (also max_results); more matches exist: truncated \"max\"")), ("timeout_ms", T("integer", "default 5000")),
                ("rects", T("boolean", "add rect [x,y,w,h] (physical screen pixels)"))), "window", "target"),
        Tool("act", "Action via UIA pattern or Win32 message (no mouse), then verification. action: invoke|click|toggle|set_toggle(state on/off)|expand|collapse|select(value for a Win32 combo box)|set_value(text, secret)|type(text, secret, clear)|focus|scroll_into_view. " +
            "set_value replaces the value (Win32 edit fields like a keystroke, so dialogs notice it); type sends keystrokes (WM_CHAR) to this one Win32 edit field in the background (not for web content: use set_value). " +
            "type on a console window (Windows Terminal, classic console) WITHOUT target writes the text into the console input buffer of the program in it (\\n = Enter; optional pid when several tabs, secret hides console_tail); " +
            "set_value on a Win32 drop-down list chooses the entry with exactly this text like a user selection (CB_SETCURSEL + CBN_SELCHANGE + CBN_SELENDOK); select on an entry of a combo box list does the same; " +
            "on a combo box with an edit field, text equal to an entry chooses it, other text is written (in_list:false). " +
            "set_value on a date/time picker (SysDateTimePick32): yyyy-MM-dd or dd.MM.yyyy, optionally with HH:mm[:ss], or only HH:mm[:ss]; the control notifies the program (notified:false + unverifiable if not). " +
            "set_value on a RangeValue control (slider, spinner, numeric up/down without a writable Value pattern): number using '.' as decimal separator (validated against min/max). " +
            "select with value on a Win32 combo box chooses the entry like set_value; click posts WM_LBUTTONDOWN/UP to the window under the element's centre (no real mouse, no foreground) for buttons that ignore invoke (MFC, custom-drawn UIs, control ID 0); " +
            "select on a list view row works like an arrow key (the program reacts as to a key press); select on a tab chooses it with notification; " +
            "select with within on a Win32 list box searches all rows natively. A disabled target is retried until timeout_ms (max 120000). " +
            "invoke that starts a program waits up to late_window_ms (default 12000) for its window. hidden_opened: windows of processes outside the allowlist appeared. " +
            "invoke on a Win32/WinForms push button posts WM_COMMAND(BN_CLICKED) and returns at once even if a modal dialog follows; pending_call: the program is still inside a UIA click, " +
            "UIA to it is blocked until the dialog it opened is closed; invoke on a dialog push button by name/aid then works without UIA (native:true, also after uia_timeout). " +
            "select on a list view row reports list.selected (rows selected now): check it before acting on 'the current selection'. " +
            "within must name exactly one element (ambiguous_within otherwise); not_found inside within names the scope (within) and, for lists, list.selected. " +
            "Result effect: changed|window_opened|window_closed|unchanged|already|value_set|unverifiable|clipboard_changed|dialog_opened " +
            "(dialog_opened: a dialog appeared inside web content, its buttons with IDs in dialog.buttons); set_value/type also report reacted (did anything outside the field change; " +
            "value_set = value is in the Win32 field, nothing else reacted); " +
            "foreground_changed if the program activated a window itself (Chromium does that on focus). " +
            "Error blocked (with blocking_windows) if a message box or dialog of the program disables the window; app_hung only after waiting timeout_ms (waited_hung_ms); " +
            "not_found names active_tab when the window has Win32 tabs, minimized:true with a hint when the window is minimized, and for name/name_contains selectors (without aid) may include aid_matches and closest.",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)), ("action", T("string", "see description")),
                ("state", T("string", "on|off for set_toggle")), ("text", T("string", "for set_value and type")), ("value", T("string", "select on a Win32 combo box: the entry text")),
                ("clear", T("boolean", "type: replace the existing text instead of appending")),
                ("notify", T("boolean", "set_value on Win32 edit fields: false = plain WM_SETTEXT without keystroke (default true)")),
                ("secret", T("boolean", "text is secret: not read back and never logged")),
                ("method", T("string", "invoke forces UIA Invoke instead of WM_COMMAND for Win32 buttons")),
                ("fallback", T("string", "auto: on 'unchanged' try a second way (BM_CLICK/DoDefaultAction)")),
                ("verify", Any("full (default: waits up to verify_ms for an effect; ends as \"unchanged\" with quiet_exit:true once the program has " +
                    "been silent for 1000 ms: no window or object event) | fast (skips close-grace and outside-field reaction polling, " +
                    "silence limit 250 ms) | " +
                    "events (reads nothing from the window, only listens to the program's own accessibility events: \"reacted\" once they " +
                    "settle, \"silent\" after 250 ms without any; says that the program answered, not what changed, and a plain click often " +
                    "\"reacts\" through focus alone; default budget 1000 ms) | " +
                    "none (send and return without waiting, effect \"sent\"); true = full, false = none")),
                ("verify_ms", T("integer", "time to wait for the effect, default 2500 (a short budget such as 300 also ends full verification early)")),
                ("quiet_ms", T("integer", "silence of the program after which full/fast stop waiting as \"unchanged\" (default full 1000, fast 250, at least 100); " +
                    "0 = always wait the whole verify_ms, for an action whose effect follows a silent pause (answer from a server)")),
                ("after_read", T("string", "auto | diff | tree | compact: attach the post-action window read (or newly opened dialog) with fresh IDs to this response")),
                ("compact", T("boolean", "use compact read when after_read is set")),
                ("timeout_ms", T("integer", "search and wait for an enabled target, default 10000, max 120000")),
                ("late_window_ms", T("integer", "invoke started a program: wait this long for its window, default 12000"))), "window", "target", "action"),
        Tool("menu", "Menu path in ONE call: menu bar (path[0] = menu) or context menu of an element (context). Example path [\"Action\",\"All Tasks\",\"Export...\"] (labels in the UI language). " +
            "Only a menu name: effect menu_opened with its items (closed again unless keep_open). A command that starts another program: " +
            "window_opened (its window) or process_started. Error blocked (with blocking_windows) if a message box or dialog of the program is open. " +
            "A path ending at a submenu lists its items. Win32 menu bars open natively with the keyboard (method:\"uia\" forces UIA); " +
            "context menus fall back to a right click on the element in the background.",
            Obj(("window", Any(WinDesc)), ("path", T("array", "menu items, '&' and '...' are ignored")),
                ("context", Any("open the context menu of this element (" + SelDesc + ")")), ("verify_ms", T("integer", "default 2500, up to 12000 for a busy native menu owner when omitted")),
                ("keep_open", T("boolean", "path ending at a menu: leave it open (default false)")),
                ("method", T("string", "uia: open the menu bar via UIA instead of the keyboard")),
                ("after_read", T("string", "auto | diff | tree | compact: attach the post-action window read (or opened dialog) with fresh IDs")),
                ("compact", T("boolean", "use compact read when after_read is set"))), "window", "path"),
        Tool("wait", "Wait on the machine (adaptive polling, no LLM roundtrips) until a window/element appears, disappears or becomes enabled, or until any condition in 'any' holds. Fails immediately on ambiguous_within or bad_args instead of polling until timeout.",
            Obj(("window", Any(WinDesc)), ("element", Any(SelDesc)), ("gone", T("boolean", "wait for disappearance")),
                ("enabled", T("boolean", "with element and !gone: wait until the element's enabled state matches")),
                ("any", T("array", "wait until ANY condition holds (1-20 entries); each entry has exactly one of: {element, gone?, enabled?}, {window_opened: true|{process,title,title_contains,class}}, {window_closed: true}, {changed: true}")),
                ("after_read", T("string", "auto | diff | tree | compact: attach the window read once the condition is met")),
                ("compact", T("boolean", "use compact read when after_read is set")),
                ("timeout_ms", T("integer", "default 10000, max 60000")))),
        Tool("batch", "Run multiple core kraft steps (act, wait, verify, menu, read, find, close, launch, kill, windows) in ONE call on the machine. Stops on the first error or failed verify and returns all results so far plus optional after_read.",
            Obj(("window", Any("Optional default " + WinDesc + " inherited by steps that omit window; a step may also set window:\"opened\" to target the window opened by an earlier step")),
                ("steps", T("array", "1 to 50 objects: {tool: \"act\"|\"wait\"|\"verify\"|..., args: {...}}")),
                ("fast", T("boolean", "default false: when true, intermediate act steps (before the last act) use verify:\"fast\" unless they set verify explicitly")),
                ("verify", Any("full | fast | events | none (or true/false): verify mode for every act step that does not set its own; takes precedence over fast")),
                ("reuse_targets", T("boolean", "default true: a step with the same selector and window as an earlier step reuses that element while every " +
                    "step in between found that nothing happened (unchanged, already, silent, or a reading tool) and the element still matches and is visible; " +
                    "after any other outcome, and for selectors with index, within or ref and list rows, the search runs again")),
                ("after_read", T("string", "auto | diff | tree | compact: attach the final window read (also on failure, for immediate diagnosis)")),
                ("compact", T("boolean", "use compact read when after_read is set")),
                ("follow_window", T("boolean", "default true: if a wizard replaces its window handle (replaced_by), follow the new handle automatically")),
                ("stop_on_error", T("boolean", "default true: stop at the first error or failed verify"))), "steps"),
        Tool("verify", "Check conditions in ONE call without operating anything; ok:false is a normal result (failed = number of unmet checks). " +
            "checks: list of objects with exactly one condition each: {element: <target as in act>, exists|enabled|selected|focused: bool}, " +
            "{element, value|value_contains|name: text}, {element, toggle: on|off|mixed}, {window_open|window_closed: {title|title_contains|process}} (top-level windows of allowed programs). " +
            "Each check returns index, ok, actual, expected, reason. Values of password fields are never compared or returned (reason secret_field). " +
            "wait_ms (default 0, max 30000): check again every 250 ms until all hold.",
            Obj(("window", Any(WinDesc)), ("checks", T("array", "conditions, see description (at most 50)")),
                ("wait_ms", T("integer", "default 0, max 30000"))), "checks"),
        Tool("close", "Close a window politely (WindowPattern.Close or WM_CLOSE) and verify. A dialog without a Cancel button (Yes/No box) gives close_refused with its buttons: answer it with act invoke.",
            Obj(("window", Any(WinDesc)), ("verify_ms", T("integer", "default 3000"))), "window"),
        Tool("launch", "Start an allowed program (names from config.json 'launch', or path: a file matching an allow_paths rule with launch:true, e.g. an installer); returns pid and its window. Programs that hand the window to another process (Store apps, Settings, File Explorer, a running browser): the single new window of an allowed process, marked handed_off. If the started process exits early without a new window and an allowed window of the same executable is already open, returns after a short 2 s grace period instead of waiting the full timeout (window:null with existing_window/existing_windows, or reused:true when reuse_existing is set).",
            Obj(("name", T("string", "e.g. eventvwr, certmgr, services")), ("path", T("string", "full path of an .exe allowed by allow_paths (instead of name)")),
                ("reuse_existing", T("boolean", "default false: if a single allowed top-level window of the same executable (optionally matching wait_title) is already open, return it immediately with reused:true without spawning; matches executable only, not command-line arguments")),
                ("wait_title", T("string", "wait until the window title contains this text (browser page loaded), within timeout_ms")),
                ("after_read", T("string", "auto | diff | tree | compact: attach the initial window read once ready")),
                ("compact", T("boolean", "use compact read when after_read is set")),
                ("timeout_ms", T("integer", "default 30000, max 60000")))),
        Tool("kill", "Terminate a self-started process (only pids from launch).", Obj(("pid", T("integer", "pid"))), "pid"),
        Tool("record", "Action recorder. start: from now on every act, menu, close, launch and kill becomes a step with an image of the window " +
            "before (target element framed and numbered) and after, a caption, effect and timing; passed-through cua-driver calls that change something " +
            "are listed without images. stop: ends it; result has the folder with index.html (report), steps.md (Markdown) and steps.json. " +
            "status, list: running / recent recordings. Secret input is never shown and its field is blacked out in the after image. " +
            "The report is rewritten after every step; a recording survives an agent restart.",
            Obj(("action", T("string", "start | stop | status | list")), ("label", T("string", "start: title of the recording, also part of the folder name")),
                ("lang", T("string", "start: en (default) or de, language of captions and report")),
                ("images", T("string", "start: both (default) | after | none")),
                ("show_text", T("boolean", "start: show typed/set text in captions (default true; never for secret input or password fields)")),
                ("max_steps", T("integer", "start: default 300, max 1000"))), "action"),
        Tool("screenshot", "Image of a window (allowlist) or the desktop, fully rendered and DPI-correct. auto: screen crop " +
            "if the window is unobstructed, otherwise PrintWindow(PW_RENDERFULLCONTENT): one capture with content is returned at once, a blank " +
            "(one-colour) capture is repeated until two agree (stable:true always compares two). Result: image plus rect " +
            "(physical screen pixels), scale, method, complete. Screen point = rect[0..1] + image point / scale; never converted implicitly. " +
            "Black edge lines of the window border (DWM, missing in PrintWindow) are trimmed: border_trimmed [l,t,r,b], rect shrinks with them.",
            Obj(("window", Any(WinDesc)), ("desktop", T("boolean", "entire screen (all monitors), instead of window")),
                ("region", T("array", "[x,y,w,h]: window image pixels from the top-left corner (after border trim, which can differ by method), or screen pixels with desktop")),
                ("restore", T("boolean", "minimized window: restore it without activating, take the image, minimize it again")),
                ("method", T("string", "auto (default) | screen | printwindow")), ("format", T("string", "jpeg (default) | png")),
                ("quality", T("integer", "JPEG quality 1-100, default 80")),
                ("max_dim", T("integer", "long edge at most this long (0 = full resolution, default)")),
                ("stable", T("boolean", "PrintWindow: capture until two consecutive images are pixel-identical even if the first has content (window still painting), default false")))),
    };

    /// Time budget per tool (ms); after that the server responds with timeout.
    public static int Budget(string name, JsonObject a)
    {
        int t(string k, int d, int max) => Math.Min(a.Int(k, d), max);
        return Recorder.ExtraBudget(name) + name switch
        {
            "record" => 15000,
            "read" => (a["collect"] != null ? t("timeout_ms", 30000, 60000) : t("timeout_ms", 4000, 20000)) + 3000,
            "find" => t("timeout_ms", 5000, 20000) + 2000,
            // act: wait for a late window (late_window_ms) and the click after a selection without reaction
            "act" => t("timeout_ms", 10000, 120000) + t("verify_ms", 2500, 15000) * 3 + t("late_window_ms", 12000, 30000) + 6000 + (a["after_read"] != null ? 5000 : 0),
            // menu: second attempt after 1.5 s, window of a started program up to 12 s
            "menu" => t("timeout_ms", 10000, 30000) * 2 + t("verify_ms", 2500, 15000) + 16000 + (a["after_read"] != null ? 5000 : 0),
            "wait" => t("timeout_ms", 10000, 60000) + 3000 + (a["after_read"] != null ? 5000 : 0),
            "verify" => t("wait_ms", 0, 30000) + 15000,
            "batch" => BatchBudget(a),
            "launch" => t("timeout_ms", 30000, 60000) + 2000 + (a["after_read"] != null ? 5000 : 0),
            "screenshot" => 15000,
            _ when Extensions.Tools.TryGetValue(name, out var x) => x.Budget(a),
            _ => 10000,
        };
    }

    static int BatchBudget(JsonObject a)
    {
        var list = new List<int>();
        if (a["steps"] is JsonArray steps)
            foreach (var n in steps)
                if (n is JsonObject st && st.Str("tool") is string tn && Decide.BatchAllowedTools.Contains(tn))
                    list.Add(Budget(tn, st["args"] as JsonObject ?? new JsonObject()));
        if (a["after_read"] != null) list.Add(5000);
        return Decide.BatchBudget(list);
    }

    public static JsonObject Run(string name, JsonObject a) => name switch
    {
        "windows" => WindowsTool(a),
        "read" => Uia.Read(a),
        "find" => Uia.Find(a),
        "act" => Uia.Act(a),
        "menu" => Uia.Menu(a),
        "wait" => Uia.Wait(a),
        "verify" => Uia.VerifyChecks(a),
        "batch" => Uia.Batch(a),
        "close" => Uia.Close(a),
        "launch" => Server.Launch(a),
        "kill" => Server.Kill(a),
        "probe" => Uia.Probe(a),
        "screenshot" => Capture.Run(a),
        "record" => Recorder.Tool(a),
        _ when Extensions.Tools.TryGetValue(name, out var x) => x.Run(a),
        _ => throw new ToolError("unknown_tool", "Unknown tool: " + name),
    };

    static JsonObject WindowsTool(JsonObject a)
    {
        var all = Wins.All();
        var ok = all.Where(w => w.Allowed);
        if (a.Str("process") is string p) ok = ok.Where(w => string.Equals(w.Proc, p, StringComparison.OrdinalIgnoreCase));
        if (a.Str("title_contains") is string tc) ok = ok.Where(w => w.Title.Contains(tc, StringComparison.OrdinalIgnoreCase));
        var arr = new JsonArray(ok.Select(w => (JsonNode)w.ToJson()).ToArray());
        var res = new JsonObject
        {
            ["windows"] = arr,
            ["hidden_not_allowed"] = all.Count(w => !w.Allowed),
            ["foreground_allowed"] = all.FirstOrDefault(w => w.Fg) is Win f && f.Allowed,
        };
        if (Config.AllowPathsIgnored.Count > 0) res["allow_paths_ignored"] = Server.IgnoredRules();
        if (Config.LaunchIgnored.Count > 0) res["launch_ignored"] = Server.LaunchIgnored();
        var hidden = Wins.HiddenDetail(all, null);
        if (hidden.Count > 0) res["hidden"] = hidden;
        // With a process filter: say whether that process has hidden windows, so that a missing allowlist entry is obvious
        // (an installer wizard was simply missing from the list). Only by process name, never by title: a title filter would
        // let a caller probe titles of non-allowed windows substring by substring.
        if (a.Str("process") is string pf)
        {
            var hid = Wins.HiddenMatches(all, pf);
            if (hid.Count > 0)
            {
                res["hidden_matches"] = hid;
                res["hint"] = Wins.AllowHint(hid);
            }
        }
        return res;
    }
}

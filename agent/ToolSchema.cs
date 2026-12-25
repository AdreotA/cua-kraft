using System.Text.Json.Nodes;

namespace Kraft;

/// The tools/list schema of the core tools. Kept terse on purpose: every client sends it to the model
/// on every turn. ToolSchemaTests guards the size; docs/TOOLS.md holds the long explanations.
static partial class Tools
{
    static JsonObject Obj(params (string k, JsonNode v)[] p)
    {
        var o = new JsonObject();
        foreach (var (k, v) in p) o[k] = v;
        return o;
    }

    static JsonObject T(string type, string desc) => Obj(("type", type), ("description", desc));
    static JsonObject Any(string desc) => Obj(("description", desc));
    static JsonObject Int(int def, int max = 0)
    {
        var o = Obj(("type", "integer"), ("default", def));
        if (max > 0) o["maximum"] = max;
        return o;
    }
    static JsonObject Bool(bool def, string desc) => Obj(("type", "boolean"), ("default", def), ("description", desc));

    const string WinDesc = "hwnd or {title|title_contains|process|class|pid}";
    const string SelDesc = "ID (e12) or {id|name|name_contains|aid|role|class,index,within}";
    const string AfterRead = "auto|diff|tree|compact: attach a fresh read";
    const string CompactRead = "compact after_read";

    static JsonObject Tool(string name, string desc, JsonObject props, params string[] req)
    {
        var schema = Obj(("type", "object"), ("properties", props));
        if (req.Length > 0) schema["required"] = new JsonArray(req.Select(r => (JsonNode)r).ToArray());
        return Obj(("name", name), ("description", desc), ("inputSchema", schema));
    }

    internal static JsonArray CoreList() => new()
    {
        Tool("windows", "Top-level windows of allowed programs, popup menus included (hung, dpi). Fast, no UIA.",
            Obj(("process", T("string", "e.g. mmc.exe")), ("title_contains", T("string", "filter")))),

        Tool("read", "Bounded one-pass read: indented list of IDs, roles, names, state, patterns, plus a snapshot ID.",
            Obj(("window", Any(WinDesc)), ("within", Any("subtree: " + SelDesc)),
                ("max_elements", Int(400)),
                ("max_children", T("integer", "per node, default 40 (plain Win32 200)")),
                ("max_depth", Int(30)),
                ("offset", T("integer", "skip n root children (paging)")),
                ("timeout_ms", Obj(("type", "integer"), ("default", 4000), ("maximum", 60000), ("description", "max 20000 (collect: 30000, max 60000)"))),
                ("rects", T("boolean", "screen rects, physical px")),
                ("format", T("string", "text|json")),
                ("cells", T("boolean", "walk cells of natively listed list view rows")),
                ("compact", T("boolean", "drop empty layout containers, flatten")),
                ("since", T("string", "snapshot ID or latest: changes only (+ ~ -), IDs kept; same read options")),
                ("collect", Any("virtualized list: row role (ListItem); scrolls within top to bottom, returns all rows; timeout_ms max 60000")),
                ("native", T("boolean", "Win32 child windows without UIA, for uia_timeout; automatic during pending_call"))), "window"),

        Tool("find", "Find elements (bounded); IDs for act/menu. May add label (caption left of a field), invokable_ancestor, and for empty name results aid_matches, closest.",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)),
                ("max", T("integer", "20; truncated if more")),
                ("timeout_ms", Int(5000)),
                ("rects", T("boolean", "add [x,y,w,h]"))), "window", "target"),

        Tool("act", "UIA pattern or Win32 message (no mouse/focus), then verify. " +
            "set_value replaces the value: drop-down exact entry as a user pick, editable combo entry or free text (in_list:false), " +
            "date picker yyyy-MM-dd|dd.MM.yyyy [HH:mm[:ss]]|HH:mm[:ss], RangeValue number. " +
            "type: WM_CHAR into a Win32 edit (web: set_value); console window, no target: input buffer (\\n = Enter, pid = tab). " +
            "select: combo entry or value; list view row as arrow key (list.selected); tab; Win32 list box within: all rows. " +
            "click: posted click when invoke is ignored. nudge: harmless input so WPF re-checks CanExecute. invoke: buttons get BN_CLICKED, returns before modal dialogs; started programs awaited late_window_ms. " +
            "effect: changed|window_opened|window_closed|unchanged|already|value_set|unverifiable|clipboard_changed|dialog_opened (web, dialog.buttons), " +
            "plus reacted, foreground_changed, hidden_opened, pending_call (app in a UIA call until its dialog closes; its buttons by name/aid still work). " +
            "Errors: blocked (blocking_windows), app_hung, ambiguous_within, not_found (within, list.selected, active_tab, minimized, aid_matches, closest). " +
            "Disabled targets retried until timeout_ms.",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)),
                ("action", Obj(("type", "string"), ("enum", new JsonArray("invoke", "click", "toggle", "set_toggle", "expand", "collapse", "select", "set_value", "type", "nudge", "focus", "scroll_into_view")))),
                ("state", T("string", "set_toggle: on|off")),
                ("text", T("string", "set_value, type")),
                ("value", T("string", "select: combo entry")),
                ("clear", T("boolean", "type: replace")),
                ("notify", T("boolean", "false: plain WM_SETTEXT (default true)")),
                ("secret", T("boolean", "never read back or logged")),
                ("method", T("string", "invoke: force UIA Invoke")),
                ("fallback", T("string", "auto: on unchanged try BM_CLICK/DoDefaultAction")),
                ("verify", Any("full (default; unchanged + quiet_exit after quiet_ms) | fast | events (app events: reacted|silent) | none (sent); true|false")),
                ("verify_ms", Int(2500)),
                ("quiet_ms", T("integer", "silence ending full/fast: 1000/250; 0 = all of verify_ms")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("timeout_ms", Int(10000, 120000)),
                ("late_window_ms", Int(12000))), "window", "target", "action"),

        Tool("menu", "Menu path in ONE call: menu bar (path[0]) or context menu of context; labels in the UI language. " +
            "A path ending at a menu lists its items (menu_opened; closed unless keep_open). Started programs: window_opened|process_started. " +
            "Error blocked. Context menus fall back to a background right click.",
            Obj(("window", Any(WinDesc)), ("path", T("array", "items; & and ... ignored")),
                ("context", Any(SelDesc)),
                ("verify_ms", T("integer", "2500 (busy native: 12000)")),
                ("keep_open", T("boolean", "leave it open")),
                ("method", T("string", "uia: menu bar via UIA")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead))), "window", "path"),

        Tool("wait", "Wait on the machine until an element or window appears, goes or is enabled, or an entry of any holds; ambiguous_within, bad_args fail at once.",
            Obj(("window", Any(WinDesc)), ("element", Any(SelDesc)),
                ("gone", T("boolean", "wait for disappearance")),
                ("enabled", T("boolean", "wait for this enabled state")),
                ("any", T("array", "1-20 of {element,gone?,enabled?}|{window_opened:true|{process,title,title_contains,class}}|{window_closed:true}|{changed:true}")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("timeout_ms", Int(10000, 60000)))),

        Tool("batch", "Up to 50 core steps (act, wait, verify, menu, read, find, close, launch, kill, windows) in ONE call; stops at the first error or failed verify, returns all results.",
            Obj(("window", Any("default for steps; a step may use window:opened")),
                ("steps", T("array", "[{tool,args}]")),
                ("fast", T("boolean", "act steps before the last use verify fast")),
                ("verify", Any("for act steps without their own; beats fast")),
                ("reuse_targets", Bool(true, "reuse a found element while the steps since changed nothing (not index/within/ref/list rows)")),
                ("after_read", T("string", "final read, also on failure: auto|diff|tree|compact")), ("compact", T("boolean", CompactRead)),
                ("follow_window", Bool(true, "follow replaced_by")),
                ("stop_on_error", Obj(("type", "boolean"), ("default", true)))), "steps"),

        Tool("verify", "Check without acting; ok:false is normal (failed = unmet count). checks, one condition each: " +
            "{element, exists|enabled|selected|focused: bool}, {element, value|value_contains|name: text}, {element, toggle: on|off|mixed}, " +
            "{window_open|window_closed: {hwnd|title|title_contains|process|class|pid}}. Each returns index, ok, actual, expected, reason; password values never (secret_field).",
            Obj(("window", Any(WinDesc)), ("checks", T("array", "max 50")),
                ("wait_ms", T("integer", "recheck every 250 ms until all hold; 0 (default) to 30000"))), "checks"),

        Tool("close", "Close politely (WindowPattern.Close/WM_CLOSE), verify. No Cancel button: close_refused with its buttons, answer with act.",
            Obj(("window", Any(WinDesc)), ("verify_ms", Int(3000))), "window"),

        Tool("launch", "Start an allowed program (config launch name, allow_paths file with launch:true; local mode: Windows programs by file name, e.g. notepad.exe); returns pid and window. " +
            "handed_off: window of another process (Store apps, Explorer, browser). " +
            "Early exit while a same-exe window is open: returns after 2 s with window:null and existing_window(s).",
            Obj(("name", T("string", "e.g. eventvwr, certmgr")),
                ("path", T("string", "full .exe path (allow_paths)")),
                ("reuse_existing", T("boolean", "return the single open same-exe window (reused:true)")),
                ("wait_title", T("string", "wait for a title containing this")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("timeout_ms", Int(30000, 60000)))),

        Tool("kill", "Terminate a process started by launch.", Obj(("pid", Obj(("type", "integer")))), "pid"),

        Tool("record", "Recorder. start: each act, menu, close, launch, kill becomes a step with before/after images, caption, effect, timing. " +
            "stop: folder with index.html, steps.md, steps.json. status, list. Secret input is never shown. Survives restarts.",
            Obj(("action", T("string", "start|stop|status|list")),
                ("label", T("string", "start: title")),
                ("images", T("string", "both (default)|after|none")),
                ("show_text", Bool(true, "typed text in captions, never secrets")),
                ("max_steps", Int(300, 1000))), "action"),

        Tool("screenshot", "Image of an allowed window or the desktop, DPI-correct; auto: screen crop if unobstructed, else PrintWindow. " +
            "Returns rect (physical px), scale, method, complete, border_trimmed; screen point = rect[0..1] + image point / scale.",
            Obj(("window", Any(WinDesc)), ("desktop", T("boolean", "all screens")),
                ("region", T("array", "[x,y,w,h] image px (screen px with desktop)")),
                ("restore", T("boolean", "minimized: capture without activating")),
                ("method", T("string", "auto|screen|printwindow")),
                ("format", T("string", "jpeg|png")),
                ("quality", T("integer", "JPEG, default 80")),
                ("max_dim", T("integer", "long edge, 0 = full")),
                ("stable", T("boolean", "PrintWindow until two images match")))),
    };
}

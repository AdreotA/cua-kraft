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
    const string AfterRead = "auto|diff|tree|compact|visual|auto_visual: attach fresh read/image";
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

        Tool("read", "Bounded read: indented IDs, roles, names, state, patterns, snapshot ID. visual:\"auto\" attaches a screenshot + capture_id in the same call when no readable controls exist.",
            Obj(("window", Any(WinDesc)), ("within", Any("subtree: " + SelDesc)),
                ("max_elements", Int(400)),
                ("max_children", T("integer", "per node, default 40 (Win32 200)")),
                ("max_depth", Int(30)),
                ("offset", T("integer", "skip n root children")),
                ("timeout_ms", Obj(("type", "integer"), ("default", 4000), ("maximum", 60000), ("description", "max 20000 (collect: 30000, max 60000)"))),
                ("rects", T("boolean", "screen rects, physical px")),
                ("format", T("string", "text|json")),
                ("cells", T("boolean", "walk cells of native list rows")),
                ("compact", T("boolean", "drop layout containers, flatten")),
                ("since", T("string", "snapshot ID or latest: changes only (+ ~ -)")),
                ("collect", Any("virtualized list row role (ListItem); scrolls top to bottom")),
                ("native", T("boolean", "Win32 child windows without UIA")),
                ("visual", T("string", "auto|always|never: attach screenshot if no readable controls (or always)")),
                ("max_dim", T("integer", "visual screenshot long edge, default 1280"))), "window"),

        Tool("find", "Find elements (bounded); IDs for act/menu. Adds label, invokable_ancestor, aid_matches, closest.",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)),
                ("max", T("integer", "20; truncated if more")),
                ("timeout_ms", Int(5000)),
                ("rects", T("boolean", "add [x,y,w,h]"))), "window", "target"),

        Tool("act", "UIA/Win32 first (no mouse/focus), visual pointer/key input when needed, then verify. " +
            "UIA: invoke (BN_CLICKED, modal-safe), click, toggle, set_toggle, expand, collapse, select, set_value (edits/combos/date/RangeValue), type (WM_CHAR or console/Unicode), nudge, focus, scroll_into_view. " +
            "Visual/key: click/double_click/right_click/move/scroll/drag (target or x,y + capture_id; pass both target + x,y for UIA-first fallback in one call), key (keys:\"ctrl+s\"|\"return\"). " +
            "effect: changed|window_opened|window_closed|unchanged|already|value_set|unverifiable|clipboard_changed|dialog_opened, " +
            "plus reacted, foreground_changed, hidden_opened, pending_call, visual_change. " +
            "Errors: blocked, app_hung, ambiguous_within, not_found, user_active, occluded.",
            Obj(("window", Any(WinDesc)), ("target", Any(SelDesc)),
                ("action", Obj(("type", "string"), ("enum", new JsonArray("invoke", "click", "double_click", "right_click", "drag", "scroll", "move", "key", "toggle", "set_toggle", "expand", "collapse", "select", "set_value", "type", "nudge", "focus", "scroll_into_view")))),
                ("x", T("number", "click/drag/scroll/move X (image px with capture_id, else window/screen px)")),
                ("y", T("number", "Y coordinate")),
                ("to_x", T("number", "drag end X")), ("to_y", T("number", "drag end Y")),
                ("capture_id", T("string", "from screenshot/read visual: exact image->window point")),
                ("coords", T("string", "window (default)|screen")), ("scale", T("number", "manual scale divisor")),
                ("delta", T("integer", "scroll notches (+up, -down, default -3)")),
                ("horizontal", T("boolean", "horizontal scroll")),
                ("keys", Any("key chord: \"ctrl+s\", \"return\" or [\"ctrl\",\"s\"]")),
                ("delivery", T("string", "auto|background|foreground")),
                ("restore_focus", T("boolean", "restore previous window/cursor after foreground input")),
                ("respect_user_ms", T("integer", "abort foreground input if user acted within N ms")),
                ("state", T("string", "set_toggle: on|off")),
                ("text", T("string", "set_value, type")),
                ("value", T("string", "select: combo entry")),
                ("clear", T("boolean", "type: replace")),
                ("notify", T("boolean", "false: plain WM_SETTEXT")),
                ("secret", T("boolean", "never read back or logged")),
                ("method", T("string", "invoke: force UIA Invoke")),
                ("fallback", T("string", "auto: on unchanged try BM_CLICK/DoDefaultAction")),
                ("verify", Any("full|fast|events|none|true|false")),
                ("verify_ms", Int(2500)),
                ("quiet_ms", T("integer", "silence ending verify; 0 = full verify_ms")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("visual", T("string", "auto|always|never for after_read")),
                ("timeout_ms", Int(10000, 120000)),
                ("late_window_ms", Int(12000))), "window", "action"),

        Tool("menu", "Menu path in ONE call: menu bar (path[0]) or context menu of context. " +
            "Path ending at a menu lists items (menu_opened). Started programs: window_opened|process_started. Error blocked.",
            Obj(("window", Any(WinDesc)), ("path", T("array", "items; & and ... ignored")),
                ("context", Any(SelDesc)),
                ("verify_ms", T("integer", "2500 (busy native: 12000)")),
                ("keep_open", T("boolean", "leave it open")),
                ("method", T("string", "uia: menu bar via UIA")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead))), "window", "path"),

        Tool("wait", "Wait on the machine until element/window appears, goes or is enabled, or any entry holds.",
            Obj(("window", Any(WinDesc)), ("element", Any(SelDesc)),
                ("gone", T("boolean", "wait for disappearance")),
                ("enabled", T("boolean", "wait for enabled state")),
                ("any", T("array", "1-20 of {element,gone?,enabled?}|{window_opened:...}|{window_closed:true}|{changed:true}")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("timeout_ms", Int(10000, 60000)))),

        Tool("batch", "Up to 50 core steps (act, wait, verify, menu, read, find, close, launch, kill, windows) in ONE call; stops on first error or failed verify.",
            Obj(("window", Any("default for steps; window:\"opened\" targets newly opened window")),
                ("steps", T("array", "[{tool,args}]")),
                ("fast", T("boolean", "act steps before last use verify fast")),
                ("verify", Any("default verify for act steps")),
                ("reuse_targets", Bool(true, "reuse found elements while unchanged")),
                ("after_read", T("string", "final read/image, also on failure: auto|diff|tree|compact|visual|auto_visual")),
                ("compact", T("boolean", CompactRead)),
                ("visual", T("string", "auto|always|never for after_read")),
                ("restore_focus", T("boolean", "restore foreground window once at end")),
                ("follow_window", Bool(true, "follow replaced_by")),
                ("stop_on_error", Obj(("type", "boolean"), ("default", true)))), "steps"),

        Tool("verify", "Check without acting; ok:false is normal (failed = unmet count). Checks: " +
            "{element, exists|enabled|selected|focused}, {element, value|value_contains|name}, {element, toggle: on|off|mixed}, " +
            "{window_open|window_closed}. Password values never returned (secret_field).",
            Obj(("window", Any(WinDesc)), ("checks", T("array", "max 50")),
                ("wait_ms", T("integer", "recheck every 250 ms; 0 to 30000"))), "checks"),

        Tool("close", "Close politely (WindowPattern.Close/WM_CLOSE), verify. No Cancel: close_refused with buttons.",
            Obj(("window", Any(WinDesc)), ("verify_ms", Int(3000))), "window"),

        Tool("launch", "Start an allowed program (config launch name, allow_paths launch:true, or local Windows program); returns pid and window.",
            Obj(("name", T("string", "e.g. eventvwr, certmgr")),
                ("path", T("string", "full .exe path (allow_paths)")),
                ("reuse_existing", T("boolean", "return single open same-exe window")),
                ("wait_title", T("string", "wait for title containing this")),
                ("after_read", T("string", AfterRead)), ("compact", T("boolean", CompactRead)),
                ("timeout_ms", Int(30000, 60000)))),

        Tool("kill", "Terminate a process started by launch.", Obj(("pid", Obj(("type", "integer")))), "pid"),

        Tool("record", "Action recorder (start|stop|status|list): before/after images, captions, HTML/Markdown report. Secrets never shown.",
            Obj(("action", T("string", "start|stop|status|list")),
                ("label", T("string", "start: title")),
                ("images", T("string", "both (default)|after|none")),
                ("show_text", Bool(true, "typed text in captions, never secrets")),
                ("max_steps", Int(300, 1000))), "action"),

        Tool("screenshot", "Window or desktop image, DPI-correct; auto: screen crop if unobstructed, else PrintWindow. " +
            "Returns capture_id, rect (physical px), scale, method, complete, border_trimmed.",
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

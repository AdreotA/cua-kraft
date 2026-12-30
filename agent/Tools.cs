using System.Text.Json.Nodes;

namespace Kraft;

static partial class Tools
{
    public const string Instructions =
        "cua-kraft: single entry point for Windows GUIs — UI Automation & Win32 messages first (precise, verified, no mouse/focus), " +
        "with built-in visual fallback when a window exposes no readable controls. " +
        "Fast workflow: windows -> read (compact:true, visual:\"auto\" attaches a screenshot + capture_id in the same call if no controls are readable) " +
        "-> batch/act (UIA target first; x/y with capture_id for click/double_click/right_click/drag/scroll/move, key for hotkeys, type for text; " +
        "after_read:\"auto\"|\"auto_visual\"|\"visual\" returns the updated UI or screenshot in the same call). " +
        "kraft only operates programs on the allowlist. Password values are never returned. " +
        "Images: screenshot or visual fallback (JPEG/PNG, physical pixels, rect + scale + capture_id).";

    public static string PassInstructions => !Config.Passthrough ? " Passthrough to cua-driver is disabled on the machine." :
        " All other tools (list_windows, get_window_state, click, type_text, ...) belong to cua-driver and are forwarded there " +
        "unchanged; the kraft allowlist does NOT apply to them. Exception: desktop x/y without capture_id are always treated " +
        "as real screen pixels (even after a downscaled get_desktop_state; coordinates from such an image only with capture_id).";

    public static readonly HashSet<string> CoreNames = new() { "windows", "read", "find", "act", "menu", "wait", "verify", "batch", "close", "launch", "kill", "screenshot", "record" };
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

    public static JsonArray List()
    {
        var l = CoreList();
        // act actions from extensions belong in the action enum, or strict clients reject them
        if (Extensions.Actions.Count > 0 && l.FirstOrDefault(t => (string)t["name"] == "act")?["inputSchema"]?["properties"]?["action"]?["enum"] is JsonArray actions)
            foreach (var n in Extensions.Actions.Keys.OrderBy(k => k, StringComparer.Ordinal)) actions.Add(n);
        foreach (var t in Extensions.Tools.Values) l.Add(t.Schema.DeepClone());
        return l;
    }

    /// Time budget per tool (ms); after that the server responds with timeout.
    public static int Budget(string name, JsonObject a)
    {
        int t(string k, int d, int max) => Math.Min(a.Int(k, d), max);
        return Recorder.ExtraBudget(name) + name switch
        {
            "record" => 15000,
            "read" => (a["collect"] != null ? t("timeout_ms", 30000, 60000) : t("timeout_ms", 4000, 20000)) + 3000 + (a["visual"] != null ? 8000 : 0),
            "find" => t("timeout_ms", 5000, 20000) + 2000,
            // act: wait for a late window (late_window_ms) and the click after a selection without reaction
            "act" => t("timeout_ms", 10000, 120000) + t("verify_ms", 2500, 15000) * 3 + t("late_window_ms", 12000, 30000) + 6000 + (a["after_read"] != null ? 8000 : 0),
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
        if (a["after_read"] != null) list.Add(8000);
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
        "screenshot" => Capture.Run(a),
        "record" => Recorder.Tool(a),
        _ when Extensions.Tools.TryGetValue(name, out var x) => x.Run(a),
        _ => throw new ToolError("unknown_tool", "Unknown tool: " + name),
    };

    static JsonObject WindowsTool(JsonObject a)
    {
        a.CheckTexts();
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

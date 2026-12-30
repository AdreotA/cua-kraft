using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Kraft;

/// Platform-independent parts of the action recorder (Recorder.cs): which calls are recorded, the human caption of a
/// step, what of the arguments may be shown, and the HTML/Markdown report. Unit-tested
/// (tests/Kraft.Tests/RecordTextTests.cs), so nothing here touches Windows, files or the screen.
static class RecordText
{
    /// kraft tools that change something: recorded with images before and after.
    public static readonly HashSet<string> Mutating = new() { "act", "menu", "close", "launch", "kill" };
    /// Checks: recorded with an image after (the state that was checked), no image before.
    public static readonly HashSet<string> Checks = new() { "verify" };
    public static bool Records(string tool) => Mutating.Contains(tool) || Checks.Contains(tool);

    /// Passed-through cua-driver tools that only read: not recorded. Every other passed-through tool is recorded as a
    /// text-only step (kraft cannot attribute a window to it reliably, so no images).
    static readonly string[] ReadPrefixes = { "get_", "list_", "check_", "debug_", "health", "zoom", "page", "verify", "parse_", "describe" };

    public static bool RecordPass(string tool) =>
        !string.IsNullOrEmpty(tool) && !ReadPrefixes.Any(p => tool.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    static readonly Dictionary<string, string> Effects = new()
    {
        ["changed"] = "changed", ["window_opened"] = "window opened", ["window_closed"] = "window closed",
        ["unchanged"] = "no visible effect", ["already"] = "already in that state", ["value_set"] = "value set",
        ["unverifiable"] = "not verifiable", ["clipboard_changed"] = "copied to clipboard", ["dialog_opened"] = "dialog opened",
        ["menu_opened"] = "menu opened", ["process_started"] = "program started", ["closed"] = "closed",
        ["verified"] = "all conditions met", ["verify_failed"] = "conditions not met", ["sent"] = "sent (unverified)",
        ["reacted"] = "program reacted", ["silent"] = "no reaction seen",
    };

    /// "ok" (green), "warn" (no visible effect, not verifiable) or "error" (red) for the badge colour.
    public static string Severity(bool ok, string effect) =>
        !ok || effect == "verify_failed" ? "error" : effect is "unchanged" or "unverifiable" or "silent" ? "warn" : "ok";

    public static string EffectLabel(string effect, string code)
    {
        if (effect == null) return code == null ? "done" : "error: " + code;
        return Effects.TryGetValue(effect, out var t) ? t : effect;
    }

    static string Role(string role) => string.IsNullOrEmpty(role) ? "element" : role;

    static string Q(string s) => "\"" + s + "\"";

    static string Short(string s, int max = 80)
    {
        if (s == null) return "";
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > max ? s[..max] + "…" : s;
    }

    /// Whether the text of a set_value/type may appear in the report: never for secret input or a password field.
    public static bool TextShown(JsonObject args, JsonObject result, bool showText)
    {
        if (!showText || args == null) return false;
        if (Decide.ArgBool(args["secret"]) == true) return false;
        // a failed set_value/type has no result telling whether the field was a password field: do not show the text
        if (result == null && args["action"] is JsonValue av && av.TryGetValue<string>(out var act) && act is "set_value" or "type") return false;
        if (result?["target"]?["value"] is JsonValue tv && tv.TryGetValue<string>(out var v) && v == "***") return false;
        return true;
    }

    /// Human caption of a step, e.g. Invoke Button "OK".
    public static string Caption(string tool, JsonObject args, JsonObject result, bool showText, string windowTitle = null)
    {
        var t = result?["target"] as JsonObject;
        string tname = Short((string)t?["name"] ?? TargetName(args?["target"]));
        string trole = Role((string)t?["role"] ?? Decide.ArgText((args?["target"] as JsonObject)?["role"]));
        string el = tname != "" ? trole + " " + Q(tname) : trole;
        string text = Decide.ArgText(args?["text"]);
        bool secret = Decide.ArgBool(args?["secret"]) == true;
        bool shown = TextShown(args, result, showText);
        switch (tool)
        {
            case "act":
                var action = (string)args?["action"] ?? "";
                string pt = args?["x"] != null && args?["y"] != null ? "(" + args["x"] + ", " + args["y"] + ")" : null;
                string targetLabel = args?["target"] != null || t != null ? el : (pt ?? "window");
                switch (action)
                {
                    case "invoke": return "Invoke " + targetLabel;
                    case "click": return "Click " + targetLabel;
                    case "double_click": return "Double-click " + targetLabel;
                    case "right_click": return "Right-click " + targetLabel;
                    case "move": return "Move pointer to " + targetLabel;
                    case "drag":
                        string toPt = args?["to_x"] != null && args?["to_y"] != null ? "(" + args["to_x"] + ", " + args["to_y"] + ")" : "destination";
                        return "Drag " + targetLabel + " to " + toPt;
                    case "scroll":
                        int delta = Decide.ArgLong(args?["delta"]) is long dl ? (int)dl : -3;
                        string dir = delta > 0 ? "up" : "down";
                        return "Scroll " + dir + " at " + targetLabel;
                    case "key":
                        string ks = (string)result?["keys"] ?? (args?["keys"] is JsonArray ka ? string.Join("+", ka.Select(x => Decide.ArgText(x))) : Decide.ArgText(args?["keys"]) ?? text ?? "");
                        return "Press keys " + Q(Short(ks));
                    case "toggle": return "Toggle " + el;
                    case "set_toggle": return ((string)args?["state"] == "on" ? "Turn on " : "Turn off ") + el;
                    case "expand": return "Expand " + el;
                    case "collapse": return "Collapse " + el;
                    case "select": return "Select " + el;
                    case "focus": return "Focus " + el;
                    case "scroll_into_view": return "Scroll " + el + " into view";
                    case "set_value":
                        if (secret) return "Enter a secret value into " + el;
                        if (!shown) return "Enter a value into " + el + " (not shown)";
                        return "Set " + el + " to " + Q(Short(text ?? ""));
                    case "type":
                        string dest = args?["target"] != null || t != null ? el : "window";
                        if (secret) return "Type secret text into " + dest;
                        if (!shown) return "Type text into " + dest + " (not shown)";
                        return "Type " + Q(Short(text ?? "")) + " into " + dest;
                    default: return "Action " + action + " " + targetLabel;
                }
            case "menu":
                var path = args?["path"] is JsonArray pa ? string.Join(" › ", pa.Select(x => Short(Decide.ArgText(x), 40))) : "";
                if (args?["context"] != null)
                {
                    var cn = Short(TargetName(args["context"]));
                    return "Context menu of " + (cn != "" ? Q(cn) : "element") + ": " + path;
                }
                return "Menu: " + path;
            case "close":
                return "Close window " + Q(Short((string)result?["window"]?["title"] ?? windowTitle ?? WindowName(args?["window"])));
            case "launch":
                return "Start program " + Q(Short(Decide.ArgText(args?["name"]) ?? Path.GetFileName((string)args?["path"] ?? "")));
            case "verify":
                int total = (result?["checks"] as JsonArray)?.Count ?? (args?["checks"] as JsonArray)?.Count ?? 0;
                int failed = (int?)result?["failed"] ?? 0;
                if (result == null) return "Check of " + total + " conditions";
                return "Check: " + (total - failed) + " of " + total + " conditions met";
            case "kill":
                return "Terminate started program (pid " + args?["pid"] + ")";
            default:
                return "cua-driver: " + tool;
        }
    }

    static string TargetName(JsonNode sel) => sel switch
    {
        JsonObject o => Decide.ArgText(o["name"]) ?? Decide.ArgText(o["name_contains"]) ?? Decide.ArgText(o["aid"]) ?? "",
        JsonValue v when v.TryGetValue<string>(out var id) => id,
        _ => "",
    };

    static string WindowName(JsonNode w) => w switch
    {
        JsonObject o => Decide.ArgText(o["title"]) ?? Decide.ArgText(o["title_contains"]) ?? Decide.ArgText(o["process"]) ?? "",
        _ => w?.ToString() ?? "",
    };

    /// Lower-case file-system name from a free label ("Export certificate" -> "export-certificate").
    public static string Slug(string label)
    {
        if (string.IsNullOrWhiteSpace(label)) return "";
        var sb = new StringBuilder();
        foreach (var ch in label.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            char c = char.ToLowerInvariant(ch);
            // letters without a Unicode decomposition
            var tr = c switch { '\u00DF' => "ss", '\u00E6' => "ae", '\u0153' => "oe", '\u00F8' => "o", '\u0142' => "l", '\u0111' => "d", _ => null };
            if (tr != null) { sb.Append(tr); continue; }
            if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')) sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
            if (sb.Length >= 40) break;
        }
        return sb.ToString().Trim('-');
    }

    static string H(string s) => WebUtility.HtmlEncode(s ?? "");

    /// One step as stored in steps.json (written by Recorder): the fields the report needs.
    public class Step
    {
        public int N;
        public string Time, Tool, Caption, Effect, Code, Error, Window, Process, Before, After, Note;
        public bool Ok, Pass;
        public long Ms;
    }

    public static Step StepFrom(JsonObject o) => new()
    {
        N = (int?)o["step"] ?? 0, Time = (string)o["time"], Tool = (string)o["tool"], Caption = (string)o["caption"],
        Effect = (string)o["effect"], Code = (string)o["code"], Error = (string)o["error"], Window = (string)o["window"]?["title"],
        Process = (string)o["window"]?["process"], Before = (string)o["images"]?["before"], After = (string)o["images"]?["after"],
        Note = (string)o["note"], Ok = (bool?)o["ok"] ?? false, Pass = (bool?)o["passthrough"] ?? false, Ms = (long?)o["ms"] ?? 0,
    };

    /// Self-contained HTML report (inline CSS, no script, images as relative files next to it). Light and dark.
    public static string Html(string label, string started, string ended, string machine, IReadOnlyList<Step> steps)
    {
        int errors = steps.Count(s => Severity(s.Ok, s.Effect) == "error"), warns = steps.Count(s => s.Ok && Severity(true, s.Effect) == "warn");
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>")
          .Append(H(label != "" ? label : "Recording")).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n<body>\n<div class=\"rec\">\n");
        sb.Append("<header><h1>").Append(H(label != "" ? label : "Recording")).Append("</h1>\n<p class=\"meta\">")
          .Append(H(machine)).Append(" · ").Append(H(started)).Append(ended != null ? " – " + H(ended) : " · running")
          .Append("</p>\n<p class=\"sum\"><span class=\"pill\">").Append(steps.Count).Append(" steps").Append("</span>");
        if (errors > 0) sb.Append(" <span class=\"pill error\">").Append(errors).Append(errors == 1 ? " error" : " errors").Append("</span>");
        if (warns > 0) sb.Append(" <span class=\"pill warn\">").Append(warns).Append(" without visible effect").Append("</span>");
        sb.Append("</p>\n");
        if (steps.Count > 0)
        {
            sb.Append("<nav>");
            foreach (var s in steps)
                sb.Append("<a class=\"dot ").Append(Severity(s.Ok, s.Effect)).Append("\" href=\"#s").Append(s.N).Append("\" title=\"")
                  .Append(H(s.N + ". " + s.Caption)).Append("\">").Append(s.N).Append("</a>");
            sb.Append("</nav>\n");
        }
        sb.Append("</header>\n");
        if (steps.Count == 0) sb.Append("<p class=\"empty\">").Append("No steps recorded yet.").Append("</p>\n");
        foreach (var s in steps)
        {
            var sev = Severity(s.Ok, s.Effect);
            sb.Append("<section class=\"step ").Append(sev).Append("\" id=\"s").Append(s.N).Append("\">\n<div class=\"head\"><span class=\"n\">")
              .Append(s.N).Append("</span><div class=\"what\"><h2>").Append(H(s.Caption)).Append("</h2>\n<p class=\"meta\">")
              .Append(H(s.Time));
            if (s.Ms > 0) sb.Append(" · ").Append(s.Ms.ToString(CultureInfo.InvariantCulture)).Append(" ms");
            if (!string.IsNullOrEmpty(s.Window)) sb.Append(" · ").Append(H(s.Window));
            if (!string.IsNullOrEmpty(s.Process)) sb.Append(" <span class=\"proc\">").Append(H(s.Process)).Append("</span>");
            sb.Append("</p></div><span class=\"badge ").Append(sev).Append("\">").Append(H(EffectLabel(s.Effect, s.Ok ? null : s.Code ?? "error"))).Append("</span></div>\n");
            if (!s.Ok && !string.IsNullOrEmpty(s.Error)) sb.Append("<p class=\"err\">").Append(H(s.Error)).Append("</p>\n");
            if (!string.IsNullOrEmpty(s.Note)) sb.Append("<p class=\"note\">").Append(H(s.Note)).Append("</p>\n");
            if (s.Before != null || s.After != null)
            {
                sb.Append("<div class=\"shots\">");
                void fig(string file, string cap)
                {
                    sb.Append("<figure><figcaption>").Append(cap).Append("</figcaption>");
                    if (file != null) sb.Append("<a href=\"").Append(H(file)).Append("\"><img loading=\"lazy\" src=\"").Append(H(file)).Append("\" alt=\"").Append(H(cap + ": " + s.Caption)).Append("\"></a>");
                    else sb.Append("<div class=\"noimg\">").Append("no image").Append("</div>");
                    sb.Append("</figure>");
                }
                fig(s.Before, "Before");
                fig(s.After, "After");
                sb.Append("</div>\n");
            }
            sb.Append("</section>\n");
        }
        sb.Append("<footer>").Append("Recorded with cua-kraft. Frame in the before image: target of the action; black box: redacted input.")
          .Append("</footer>\n</div>\n</body>\n</html>\n");
        return sb.ToString();
    }

    /// Markdown summary (for protocols and notes): one heading per step with its after image.
    /// Text from other programs (window and element names) as Markdown text: no raw HTML for viewers that render it.
    static string Md(string s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static string Markdown(string label, string started, IReadOnlyList<Step> steps)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(Md(label != "" ? label : "Recording")).Append("\n\n")
          .Append("Started: ").Append(started).Append(", ").Append(steps.Count).Append(" steps\n\n");
        foreach (var s in steps)
        {
            sb.Append("## ").Append(s.N).Append(". ").Append(Md(s.Caption)).Append("\n\n")
              .Append(s.Time).Append(", ").Append(EffectLabel(s.Effect, s.Ok ? null : s.Code ?? "error")).Append("\n\n");
            if (!s.Ok && !string.IsNullOrEmpty(s.Error)) sb.Append("> ").Append(Md(s.Error.Replace("\n", " "))).Append("\n\n");
            var img = s.After ?? s.Before;
            if (img != null) sb.Append("![").Append(s.N).Append(". ").Append(Md(s.Caption).Replace("]", ")")).Append("](").Append(img).Append(")\n\n");
        }
        return sb.ToString();
    }

    const string Css = @"
:root { color-scheme: light dark; }
body { margin: 0; font-family: var(--font-sans, system-ui, -apple-system, 'Segoe UI', sans-serif); color: var(--foreground, #16181d); background: var(--background, #f6f7f9); }
.rec { max-width: 1280px; margin: 0 auto; padding: 24px 20px 48px; line-height: 1.45; }
header { position: sticky; top: 0; z-index: 2; background: var(--background, #f6f7f9); padding: 8px 0 12px; border-bottom: 1px solid var(--border, #dde1e6); margin-bottom: 20px; }
h1 { font-size: 1.45rem; margin: 0 0 4px; }
h2 { font-size: 1.02rem; margin: 0; font-weight: 600; }
.meta { color: var(--muted-foreground, #5d6470); font-size: .86rem; margin: 2px 0; font-variant-numeric: tabular-nums; }
.sum { margin: 8px 0 6px; }
.pill { display: inline-block; padding: 2px 10px; border-radius: 999px; font-size: .82rem; font-weight: 600; background: var(--muted, #e7eaee); }
.pill.error { background: #fde2e1; color: #a1251b; } .pill.warn { background: #fdf1d8; color: #8a5a00; }
nav { display: flex; flex-wrap: wrap; gap: 6px; margin-top: 6px; }
.dot { display: inline-flex; align-items: center; justify-content: center; min-width: 26px; height: 26px; padding: 0 6px; border-radius: 999px; font-size: .78rem; font-weight: 600; text-decoration: none; color: #fff; font-variant-numeric: tabular-nums; }
.dot.ok { background: #1f9d55; } .dot.warn { background: #c98a00; } .dot.error { background: #d23a2f; }
.step { background: var(--card, #fff); border: 1px solid var(--border, #dde1e6); border-left: 5px solid #1f9d55; border-radius: 10px; padding: 14px 16px; margin: 0 0 18px; scroll-margin-top: 150px; box-shadow: 0 1px 2px rgba(0,0,0,.04); }
.step.warn { border-left-color: #c98a00; } .step.error { border-left-color: #d23a2f; }
.head { display: flex; gap: 12px; align-items: flex-start; }
.n { flex: none; width: 30px; height: 30px; border-radius: 50%; background: var(--foreground, #16181d); color: var(--background, #fff); display: flex; align-items: center; justify-content: center; font-weight: 700; font-size: .88rem; font-variant-numeric: tabular-nums; }
.what { flex: 1; min-width: 0; }
.badge { flex: none; padding: 3px 10px; border-radius: 6px; font-size: .8rem; font-weight: 600; white-space: nowrap; }
.badge.ok { background: #dcf3e5; color: #156b3a; } .badge.warn { background: #fdf1d8; color: #8a5a00; } .badge.error { background: #fde2e1; color: #a1251b; }
.proc { font-family: var(--font-mono, ui-monospace, Consolas, monospace); font-size: .8rem; opacity: .8; }
.err { color: #a1251b; margin: 10px 0 0 42px; font-size: .9rem; }
.note { margin: 10px 0 0 42px; font-size: .88rem; color: var(--muted-foreground, #5d6470); }
.shots { display: grid; grid-template-columns: 1fr 1fr; gap: 12px; margin: 12px 0 0 42px; }
figure { margin: 0; min-width: 0; }
figcaption { font-size: .78rem; font-weight: 600; text-transform: uppercase; letter-spacing: .04em; color: var(--muted-foreground, #5d6470); margin-bottom: 4px; }
figure img { display: block; width: 100%; height: auto; border: 1px solid var(--border, #dde1e6); border-radius: 6px; background: #fff; }
.noimg { border: 1px dashed var(--border, #c9ced6); border-radius: 6px; padding: 28px 8px; text-align: center; color: var(--muted-foreground, #5d6470); font-size: .85rem; }
.empty { color: var(--muted-foreground, #5d6470); }
footer { margin-top: 28px; font-size: .8rem; color: var(--muted-foreground, #5d6470); }
@media (max-width: 760px) { .shots { grid-template-columns: 1fr; margin-left: 0; } .err, .note { margin-left: 0; } header { position: static; } }
@media (prefers-color-scheme: dark) {
  body { color: var(--foreground, #e6e8eb); background: var(--background, #121417); }
  header { background: var(--background, #121417); border-color: var(--border, #2b3037); }
  .step { background: var(--card, #1a1d21); border-color: var(--border, #2b3037); }
  .pill { background: var(--muted, #262a30); }
  .badge.ok { background: #143823; color: #7fd8a4; } .badge.warn { background: #3a2c0c; color: #f0c26a; } .badge.error { background: #42181a; color: #f3a29b; }
  .pill.error { background: #42181a; color: #f3a29b; } .pill.warn { background: #3a2c0c; color: #f0c26a; }
  figure img { border-color: var(--border, #2b3037); }
}
";
}

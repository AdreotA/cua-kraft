using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Kraft;

/// Platform-independent parts of the action recorder (Recorder.cs): which calls are recorded, the human caption of a
/// step (English or German), what of the arguments may be shown, and the HTML/Markdown report. Unit-tested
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

    public static string NormLang(string lang) => string.Equals(lang, "de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";

    static readonly Dictionary<string, string> RolesDe = new()
    {
        ["Button"] = "Schaltfläche", ["Edit"] = "Feld", ["CheckBox"] = "Kontrollkästchen", ["RadioButton"] = "Optionsfeld",
        ["ComboBox"] = "Auswahlliste", ["ListItem"] = "Listeneintrag", ["TreeItem"] = "Baumeintrag", ["TabItem"] = "Reiter",
        ["MenuItem"] = "Menüeintrag", ["Hyperlink"] = "Link", ["List"] = "Liste", ["Tree"] = "Baum", ["Document"] = "Dokument",
        ["Window"] = "Fenster", ["Pane"] = "Bereich", ["DataItem"] = "Tabellenzeile", ["Spinner"] = "Drehfeld", ["Slider"] = "Schieberegler",
        ["SplitButton"] = "Schaltfläche", ["Text"] = "Text",
    };

    static readonly Dictionary<string, (string en, string de)> Effects = new()
    {
        ["changed"] = ("changed", "geändert"), ["window_opened"] = ("window opened", "Fenster geöffnet"),
        ["window_closed"] = ("window closed", "Fenster geschlossen"), ["unchanged"] = ("no visible effect", "keine sichtbare Wirkung"),
        ["already"] = ("already in that state", "war schon so"), ["value_set"] = ("value set", "Wert gesetzt"),
        ["unverifiable"] = ("not verifiable", "nicht prüfbar"), ["clipboard_changed"] = ("copied to clipboard", "in Zwischenablage kopiert"),
        ["dialog_opened"] = ("dialog opened", "Dialog geöffnet"), ["menu_opened"] = ("menu opened", "Menü geöffnet"),
        ["process_started"] = ("program started", "Programm gestartet"), ["closed"] = ("closed", "geschlossen"),
        ["verified"] = ("all conditions met", "alle Bedingungen erfüllt"), ["verify_failed"] = ("conditions not met", "Bedingungen nicht erfüllt"),
        ["sent"] = ("sent (unverified)", "gesendet (ungeprüft)"),
        ["reacted"] = ("program reacted", "Programm hat reagiert"), ["silent"] = ("no reaction seen", "keine Reaktion erkannt"),
    };

    /// "ok" (green), "warn" (no visible effect, not verifiable) or "error" (red) for the badge colour.
    public static string Severity(bool ok, string effect) =>
        !ok || effect == "verify_failed" ? "error" : effect is "unchanged" or "unverifiable" or "silent" ? "warn" : "ok";

    static readonly Dictionary<string, string> CodesDe = new()
    {
        ["not_found"] = "nicht gefunden", ["ambiguous_target"] = "nicht eindeutig", ["blocked"] = "blockiert (Dialog offen)",
        ["timeout"] = "Zeitüberschreitung", ["wait_timeout"] = "Wartezeit überschritten", ["bad_args"] = "ungültige Angaben",
        ["not_allowed"] = "nicht erlaubt", ["window_not_found"] = "Fenster nicht gefunden", ["disabled"] = "deaktiviert",
        ["menu_not_opened"] = "Menü nicht geöffnet", ["no_pattern"] = "Aktion nicht unterstützt", ["stale_ref"] = "Verweis veraltet",
        ["occluded"] = "verdeckt", ["minimized"] = "minimiert", ["hung"] = "Programm reagiert nicht",
        ["capture_failed"] = "Bild fehlgeschlagen", ["upstream_error"] = "cua-driver-Fehler", ["error"] = "unerwarteter Fehler",
    };

    public static string EffectLabel(string effect, string code, string lang)
    {
        if (effect == null)
        {
            if (code == null) return lang == "de" ? "erledigt" : "done";
            if (lang == "de" && CodesDe.TryGetValue(code, out var cd)) return "Fehler: " + cd;
            return (lang == "de" ? "Fehler: " : "error: ") + code;
        }
        return Effects.TryGetValue(effect, out var t) ? (lang == "de" ? t.de : t.en) : effect;
    }

    static string Role(string role, string lang)
    {
        if (string.IsNullOrEmpty(role)) return lang == "de" ? "Element" : "element";
        return lang == "de" && RolesDe.TryGetValue(role, out var d) ? d : role;
    }

    static string Q(string s, string lang) => lang == "de" ? "„" + s + "“" : "\"" + s + "\"";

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
        if (args["secret"] is JsonValue sv && sv.TryGetValue<bool>(out var s) && s) return false;
        // a failed set_value/type has no result telling whether the field was a password field: do not show the text
        if (result == null && args["action"] is JsonValue av && av.TryGetValue<string>(out var act) && act is "set_value" or "type") return false;
        if (result?["target"]?["value"] is JsonValue tv && tv.TryGetValue<string>(out var v) && v == "***") return false;
        return true;
    }

    /// Human caption of a step, e.g. Invoke Button "OK" / Klick auf Schaltfläche „OK“.
    public static string Caption(string tool, JsonObject args, JsonObject result, string lang, bool showText, string windowTitle = null)
    {
        lang = NormLang(lang);
        bool de = lang == "de";
        var t = result?["target"] as JsonObject;
        string tname = Short((string)t?["name"] ?? TargetName(args?["target"]));
        string trole = Role((string)t?["role"] ?? (string)(args?["target"] as JsonObject)?["role"], lang);
        string el = tname != "" ? trole + " " + Q(tname, lang) : trole;
        string text = (string)args?["text"];
        bool secret = args?["secret"] is JsonValue sf && sf.TryGetValue<bool>(out var sb0) && sb0;
        bool shown = TextShown(args, result, showText);
        switch (tool)
        {
            case "act":
                var action = (string)args?["action"] ?? "";
                switch (action)
                {
                    case "invoke": return de ? "Klick auf " + el : "Invoke " + el;
                    case "click": return de ? "Mausklick auf " + el : "Click " + el;
                    case "toggle": return de ? el + " umgeschaltet" : "Toggle " + el;
                    case "set_toggle":
                        var st = (string)args?["state"] == "on";
                        return de ? el + (st ? " eingeschaltet" : " ausgeschaltet") : (st ? "Turn on " : "Turn off ") + el;
                    case "expand": return de ? el + " aufgeklappt" : "Expand " + el;
                    case "collapse": return de ? el + " zugeklappt" : "Collapse " + el;
                    case "select": return de ? el + " ausgewählt" : "Select " + el;
                    case "focus": return de ? "Fokus auf " + el : "Focus " + el;
                    case "scroll_into_view": return de ? el + " in Sicht gescrollt" : "Scroll " + el + " into view";
                    case "set_value":
                        if (secret) return de ? "Geheimen Wert in " + el + " eingetragen" : "Enter a secret value into " + el;
                        if (!shown) return de ? "Wert in " + el + " eingetragen (nicht angezeigt)" : "Enter a value into " + el + " (not shown)";
                        return de ? el + " auf " + Q(Short(text ?? ""), lang) + " gesetzt" : "Set " + el + " to " + Q(Short(text ?? ""), lang);
                    case "type":
                        if (secret) return de ? "Geheimen Text in " + el + " getippt" : "Type secret text into " + el;
                        if (!shown) return de ? "Text in " + el + " getippt (nicht angezeigt)" : "Type text into " + el + " (not shown)";
                        return de ? Q(Short(text ?? ""), lang) + " in " + el + " getippt" : "Type " + Q(Short(text ?? ""), lang) + " into " + el;
                    default: return (de ? "Aktion " : "Action ") + action + " " + el;
                }
            case "menu":
                var path = args?["path"] is JsonArray pa ? string.Join(" › ", pa.Select(x => Short((string)x, 40))) : "";
                if (args?["context"] != null)
                {
                    var cn = Short(TargetName(args["context"]));
                    var ce = cn != "" ? Q(cn, lang) : (de ? "Element" : "element");
                    return de ? "Kontextmenü von " + ce + ": " + path : "Context menu of " + ce + ": " + path;
                }
                return (de ? "Menü: " : "Menu: ") + path;
            case "close":
                var title = Short((string)result?["window"]?["title"] ?? windowTitle ?? WindowName(args?["window"]));
                return de ? "Fenster " + Q(title, lang) + " geschlossen" : "Close window " + Q(title, lang);
            case "launch":
                return de ? "Programm " + Q(Short((string)args?["name"] ?? Path.GetFileName((string)args?["path"] ?? "")), lang) + " gestartet" : "Start program " + Q(Short((string)args?["name"] ?? Path.GetFileName((string)args?["path"] ?? "")), lang);
            case "verify":
                int total = (result?["checks"] as JsonArray)?.Count ?? (args?["checks"] as JsonArray)?.Count ?? 0;
                int failed = (int?)result?["failed"] ?? 0;
                if (result == null) return de ? "Prüfung von " + total + " Bedingungen" : "Check of " + total + " conditions";
                return de ? "Prüfung: " + (total - failed) + " von " + total + " Bedingungen erfüllt"
                          : "Check: " + (total - failed) + " of " + total + " conditions met";
            case "kill":
                return de ? "Gestartetes Programm beendet (pid " + args?["pid"] + ")" : "Terminate started program (pid " + args?["pid"] + ")";
            default:
                return (de ? "cua-driver: " : "cua-driver: ") + tool;
        }
    }

    static string TargetName(JsonNode sel) => sel switch
    {
        JsonObject o => (string)o["name"] ?? (string)o["name_contains"] ?? (string)o["aid"] ?? "",
        JsonValue v when v.TryGetValue<string>(out var id) => id,
        _ => "",
    };

    static string WindowName(JsonNode w) => w switch
    {
        JsonObject o => (string)o["title"] ?? (string)o["title_contains"] ?? (string)o["process"] ?? "",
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
            if (c == 'ß') { sb.Append("ss"); continue; }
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
    public static string Html(string label, string lang, string started, string ended, string machine, IReadOnlyList<Step> steps)
    {
        lang = NormLang(lang);
        bool de = lang == "de";
        int errors = steps.Count(s => Severity(s.Ok, s.Effect) == "error"), warns = steps.Count(s => s.Ok && Severity(true, s.Effect) == "warn");
        var sb = new StringBuilder();
        sb.Append("<!doctype html>\n<html lang=\"").Append(lang).Append("\">\n<head>\n<meta charset=\"utf-8\">\n")
          .Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>")
          .Append(H(label != "" ? label : (de ? "Aufzeichnung" : "Recording"))).Append("</title>\n<style>\n").Append(Css).Append("</style>\n</head>\n<body>\n<div class=\"rec\">\n");
        sb.Append("<header><h1>").Append(H(label != "" ? label : (de ? "Aufzeichnung" : "Recording"))).Append("</h1>\n<p class=\"meta\">")
          .Append(H(machine)).Append(" · ").Append(H(started)).Append(ended != null ? " – " + H(ended) : de ? " · läuft" : " · running")
          .Append("</p>\n<p class=\"sum\"><span class=\"pill\">").Append(steps.Count).Append(de ? " Schritte" : " steps").Append("</span>");
        if (errors > 0) sb.Append(" <span class=\"pill error\">").Append(errors).Append(de ? " Fehler" : errors == 1 ? " error" : " errors").Append("</span>");
        if (warns > 0) sb.Append(" <span class=\"pill warn\">").Append(warns).Append(de ? " ohne sichtbare Wirkung" : " without visible effect").Append("</span>");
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
        if (steps.Count == 0) sb.Append("<p class=\"empty\">").Append(de ? "Noch keine Schritte aufgezeichnet." : "No steps recorded yet.").Append("</p>\n");
        foreach (var s in steps)
        {
            var sev = Severity(s.Ok, s.Effect);
            sb.Append("<section class=\"step ").Append(sev).Append("\" id=\"s").Append(s.N).Append("\">\n<div class=\"head\"><span class=\"n\">")
              .Append(s.N).Append("</span><div class=\"what\"><h2>").Append(H(s.Caption)).Append("</h2>\n<p class=\"meta\">")
              .Append(H(s.Time));
            if (s.Ms > 0) sb.Append(" · ").Append(s.Ms.ToString(CultureInfo.InvariantCulture)).Append(" ms");
            if (!string.IsNullOrEmpty(s.Window)) sb.Append(" · ").Append(H(s.Window));
            if (!string.IsNullOrEmpty(s.Process)) sb.Append(" <span class=\"proc\">").Append(H(s.Process)).Append("</span>");
            sb.Append("</p></div><span class=\"badge ").Append(sev).Append("\">").Append(H(EffectLabel(s.Effect, s.Ok ? null : s.Code ?? "error", lang))).Append("</span></div>\n");
            if (!s.Ok && !string.IsNullOrEmpty(s.Error)) sb.Append("<p class=\"err\">").Append(H(s.Error)).Append("</p>\n");
            if (!string.IsNullOrEmpty(s.Note)) sb.Append("<p class=\"note\">").Append(H(s.Note)).Append("</p>\n");
            if (s.Before != null || s.After != null)
            {
                sb.Append("<div class=\"shots\">");
                void fig(string file, string cap)
                {
                    sb.Append("<figure><figcaption>").Append(cap).Append("</figcaption>");
                    if (file != null) sb.Append("<a href=\"").Append(H(file)).Append("\"><img loading=\"lazy\" src=\"").Append(H(file)).Append("\" alt=\"").Append(H(cap + ": " + s.Caption)).Append("\"></a>");
                    else sb.Append("<div class=\"noimg\">").Append(de ? "kein Bild" : "no image").Append("</div>");
                    sb.Append("</figure>");
                }
                fig(s.Before, de ? "Vorher" : "Before");
                fig(s.After, de ? "Nachher" : "After");
                sb.Append("</div>\n");
            }
            sb.Append("</section>\n");
        }
        sb.Append("<footer>").Append(de ? "Aufgezeichnet mit cua-kraft. Rahmen im Vorher-Bild: Ziel der Aktion; schwarze Fläche: geschwärzte Eingabe."
                                         : "Recorded with cua-kraft. Frame in the before image: target of the action; black box: redacted input.")
          .Append("</footer>\n</div>\n</body>\n</html>\n");
        return sb.ToString();
    }

    /// Markdown summary (for protocols and notes): one heading per step with its after image.
    /// Text from other programs (window and element names) as Markdown text: no raw HTML for viewers that render it.
    static string Md(string s) => (s ?? "").Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    public static string Markdown(string label, string lang, string started, IReadOnlyList<Step> steps)
    {
        bool de = NormLang(lang) == "de";
        var sb = new StringBuilder();
        sb.Append("# ").Append(Md(label != "" ? label : de ? "Aufzeichnung" : "Recording")).Append("\n\n")
          .Append(de ? "Beginn: " : "Started: ").Append(started).Append(", ").Append(steps.Count).Append(de ? " Schritte\n\n" : " steps\n\n");
        foreach (var s in steps)
        {
            sb.Append("## ").Append(s.N).Append(". ").Append(Md(s.Caption)).Append("\n\n")
              .Append(s.Time).Append(", ").Append(EffectLabel(s.Effect, s.Ok ? null : s.Code ?? "error", de ? "de" : "en")).Append("\n\n");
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

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

/// Platform-independent decisions of the core (unit-tested in tests/Kraft.Tests, no UIA, no Win32).
static class Decide
{
    /// Number of JSON-RPC requests (response false: has "method" and a non-null "id") or responses (response true: has
    /// a non-null "id", "result" or "error" and no "method") in one line; a batch array counts its members. Lines that
    /// are not JSON, notifications and server-to-client requests count as 0, whatever text they contain.
    public static int JsonRpcCount(string line, bool response)
    {
        static bool One(JsonNode m, bool response) =>
            m is JsonObject o && o["id"] is JsonValue
            && (response ? !o.ContainsKey("method") && (o.ContainsKey("result") || o.ContainsKey("error"))
                         : o["method"] is JsonValue);
        try
        {
            var n = JsonNode.Parse(line);
            return n is JsonArray a ? a.Count(m => m != null && One(m, response)) : n != null && One(n, response) ? 1 : 0;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return 0; }
    }

    /// Win32 list view: the common control itself or a superclass of it that keeps its messages (WinForms ListView).
    public static bool IsListViewClass(string cls) =>
        cls == "SysListView32" || (cls != null && cls.StartsWith("WindowsForms10.SysListView32.", StringComparison.Ordinal));

    /// The screen cannot show the window (session disconnected, screen locked): method auto takes the window's own image.
    public static bool PreferWindowCapture(string method, int sessionState, bool locked = false) =>
        method == "auto" && (sessionState == 4 /* WTSDisconnected */ || locked);

    // ------------------------------------------------------------ Argument types

    /// Whole number of an argument, also given as text ("300"); null: not a whole number.
    public static long? ArgLong(JsonNode n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        var kind = v.GetValueKind();
        var s = kind == JsonValueKind.Number ? v.ToJsonString() : kind == JsonValueKind.String && v.TryGetValue<string>(out var t) ? t.Trim() : null;
        return s != null && decimal.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var d)
            && d == decimal.Truncate(d) && d >= long.MinValue && d <= long.MaxValue ? (long)d : null;
    }

    /// Truth value of an argument, also given as text ("true", "False"); null: neither.
    public static bool? ArgBool(JsonNode n) =>
        n is not JsonValue v ? null : v.TryGetValue<bool>(out var b) ? b
        : v.TryGetValue<string>(out var s) && bool.TryParse(s, out var p) ? p : null;

    /// Text of an argument; a number counts as its text (control IDs: {"aid": 1157}). Null: neither.
    public static string ArgText(JsonNode n) =>
        n is not JsonValue v ? null : v.TryGetValue<string>(out var s) ? s
        : v.GetValueKind() == JsonValueKind.Number ? v.ToJsonString() : null;

    /// What the caller sent instead, for the message (never the value itself: it may be a secret).
    public static string ArgKind(JsonNode n) => n switch
    {
        null => "null", JsonArray => "a list", JsonObject => "an object",
        _ => n.GetValueKind() switch { JsonValueKind.String => "text", JsonValueKind.Number => "a number", _ => "true/false" },
    };

    // ------------------------------------------------------------ System menu

    /// A popup with Close and one of Restore, Move, Size as system commands is the system menu of a window. The low four
    /// bits of a system command are used by Windows itself.
    public static bool IsSystemMenu(IEnumerable<uint> ids)
    {
        var sc = ids.Select(i => i & 0xFFF0).ToHashSet();
        return sc.Contains(0xF060 /* SC_CLOSE */) && (sc.Contains(0xF120 /* SC_RESTORE */) || sc.Contains(0xF010 /* SC_MOVE */) || sc.Contains(0xF000 /* SC_SIZE */));
    }

    /// The system menu is what a right click on this element opens: the element is, or lies on, the title bar
    /// (hit: answer to WM_NCHITTEST, 2 = HTCAPTION, 3 = HTSYSMENU).
    public static bool OwnsSystemMenu(string role, long hit) => role is "Window" or "TitleBar" or "MenuBar" || hit is 2 or 3;

    // ------------------------------------------------------------ Reading

    /// Row number in the AutomationId UI Automation gives the rows of a Win32 list view ("ListViewItem-7"); -1: none.
    public static int ListViewRowOf(string aid) =>
        aid != null && aid.StartsWith("ListViewItem-", StringComparison.Ordinal) && int.TryParse(aid.AsSpan(13), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;

    /// A read of a whole window that got nothing but the window itself, because UI Automation did not answer in time.
    public static bool OnlyRootInTime(int nodes, string truncated, string rootErr) =>
        nodes <= 1 && (truncated == "time" || rootErr == "0x80131505" /* UIA_E_TIMEOUT */);

    // A painted title bar can make an otherwise black, white (WPF), or uniform PrintWindow result look complete.
    public static bool UniformClient(int width, int height, Func<int, int, int> rgb, out int color)
    {
        color = 0;
        if (width < 16 || height < 16) return false;
        int first = rgb(width / 80, height / 80) & 0xffffff;
        for (int y = 0; y < 40; y++)
            for (int x = 0; x < 40; x++)
                if ((rgb((2 * x + 1) * width / 80, (2 * y + 1) * height / 80) & 0xffffff) != first)
                    return false;
        color = first;
        return true;
    }

    public static bool BlackClient(int width, int height, Func<int, int, int> rgb) =>
        UniformClient(width, height, rgb, out int color) && color == 0;

    public static string UniformClientCheck(int rgb)
    {
        int c = rgb & 0xffffff;
        string shade = c == 0 ? "black" : c == 0xffffff ? "white" : $"uniform (#{c:x6})";
        return $"Sampled client area is {shade}; window content may be missing";
    }

    /// Name comparison as a user reads it: without "&" accelerators, without "\t shortcut", without trailing "..."/"…",
    /// trimmed, case-insensitive.
    /// Native list row (first column text) against a selector: name = normalised equality, name_contains = case-insensitive
    /// substring; both absent = every row matches (role-only selector).
    public static bool RowMatches(string c0, string name, string nameContains)
    {
        c0 ??= "";
        if (name != null) return Norm(c0) == Norm(name);
        if (nameContains != null) return c0.Contains(nameContains, StringComparison.OrdinalIgnoreCase);
        return true;
    }

    /// Row roles a Win32 list view row may have in UIA: ListItem (classic proxy) or DataItem (MMC list views).
    /// A selector without name/name_contains takes the native row path only for DataItem (explicit row request).
    public static bool NativeRowSelector(string role, string name, string nameContains, bool hasAidOrClass)
    {
        if (hasAidOrClass) return false;
        bool listItem = string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase);
        bool dataItem = string.Equals(role, "DataItem", StringComparison.OrdinalIgnoreCase);
        if (role != null && !listItem && !dataItem) return false;
        if (name != null || nameContains != null) return true;
        return dataItem;
    }

    public static string Norm(string s)
    {
        if (s == null) return "";
        var t = s.Split('\t')[0].Replace("&", "").Trim();
        if (t.EndsWith("...")) t = t[..^3];
        if (t.EndsWith("…")) t = t[..^1];
        return t.Trim().ToLowerInvariant();
    }

    /// Result of resolving a within scope: index of the chosen match, or an error code.
    public record ScopeResult(int Pick, string Error, bool Unconfirmed);

    /// found: matches of the within selector (the search asked for index+1, or 2 to see ambiguity); index: within.index
    /// or -1; truncated: the search stopped early (time/elements); isRef: within is an ID from read/find.
    /// More than one match without index is "ambiguous_within" (never pick one silently); a single match from a truncated
    /// search is "unconfirmed" (a second match may exist): not used, the caller retries with more time.
    public static ScopeResult Scope(int found, int index, bool truncated, bool isRef)
    {
        if (index >= 0) return found > index ? new(index, null, false) : new(-1, "not_found", false);
        if (found == 0) return new(-1, "not_found", false);
        if (found > 1 && !isRef) return new(-1, "ambiguous_within", false);
        if (truncated && !isRef) return new(-1, "unconfirmed", true);
        return new(0, null, false);
    }

    /// Time for one search attempt in act/menu (they retry until their deadline while the target is missing): normally at
    /// most 4 s so that a UI that is still building gets several attempts; if the previous attempt was cut off by time,
    /// the window is simply slow and the next attempt gets everything that is left.
    public static int AttemptMs(bool lastCutByTime, long leftMs) =>
        (int)Math.Max(500, lastCutByTime ? leftMs : Math.Min(4000, leftMs));

    /// A timed-out retry cannot disprove the last observed disabled state.
    public static bool KeepDisabled(string previous, string current, string truncated) =>
        previous == "disabled" && current == "not_found" && truncated == "time";

    /// A new top-level window seen after launch (not there before the start, no menu).
    public record LaunchCand(int Pid, bool Owned, bool Titled, bool Allowed);

    /// Which new window launch reports: a titled window of the started process first. Programs that hand their window
    /// to another process (Store apps behind a stub EXE, Settings, File Explorer, a browser that is already running)
    /// never get one; then, once the started process has exited or after handOffMs, the only new titled, unowned window
    /// of an allowed process (several: none, launch must not guess). Returns the index or -1 (keep waiting).
    public static int LaunchPick(IReadOnlyList<LaunchCand> c, int startedPid, bool startedExited, long elapsedMs,
        long handOffMs = 1000)
    {
        for (int i = 0; i < c.Count; i++) if (c[i].Pid == startedPid && c[i].Titled) return i;
        if (!startedExited && elapsedMs < handOffMs) return -1;
        int pick = -1;
        for (int i = 0; i < c.Count; i++)
        {
            if (c[i].Pid == startedPid || c[i].Owned || !c[i].Titled || !c[i].Allowed) continue;
            if (pick >= 0) return -1;
            pick = i;
        }
        return pick;
    }

    /// An existing top-level window considered for launch reuse or early-exit detection.
    public record LaunchExistingCand(bool Allowed, bool IsMenu, bool Foreign, bool Owned, bool Titled, string Proc, string Image);

    /// Whether an existing window matches the target executable of launch (full image path when both are known,
    /// otherwise the process file name, case-insensitive).
    public static bool LaunchMatchesExisting(LaunchExistingCand c, string targetImage, string targetProc)
    {
        if (!c.Allowed || c.IsMenu || c.Foreign || c.Owned || !c.Titled) return false;
        if (!string.IsNullOrEmpty(targetImage) && !string.IsNullOrEmpty(c.Image))
            return string.Equals(targetImage, c.Image, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(targetProc) && !string.IsNullOrEmpty(c.Proc))
            return string.Equals(targetProc, c.Proc, StringComparison.OrdinalIgnoreCase);
        return false;
    }

    /// Indices of all existing windows matching the target executable.
    public static List<int> LaunchExistingMatches(IReadOnlyList<LaunchExistingCand> c, string targetImage, string targetProc)
    {
        var hits = new List<int>();
        for (int i = 0; i < c.Count; i++)
            if (LaunchMatchesExisting(c[i], targetImage, targetProc)) hits.Add(i);
        return hits;
    }

    /// Pick the single existing window matching the target executable: index if 1, -1 if none, -2 if ambiguous.
    public static int LaunchPickExisting(IReadOnlyList<LaunchExistingCand> c, string targetImage, string targetProc)
    {
        var hits = LaunchExistingMatches(c, targetImage, targetProc);
        return hits.Count switch { 0 => -1, 1 => hits[0], _ => -2 };
    }

    /// Whether enough time has passed since a launched process exited to treat the absence of a new window as final
    /// (leaves a short window for stub launchers whose hand-off opens a new window just after exit).
    public static bool LaunchExitGraceElapsed(bool exited, long? exitedAtMs, long nowMs, long graceMs = 2000) =>
        exited && exitedAtMs.HasValue && nowMs - exitedAtMs.Value >= graceMs;

    /// Share of an attempt for resolving the within scope; the target search inside the scope needs the rest.
    public static int ScopeMs(long attemptLeftMs) => (int)Math.Max(800, attemptLeftMs * 6 / 10);

    /// Entry of a selection list to choose for text: exact (Norm) match, never a prefix (a wrong entry is worse than an
    /// error). -1 = none.
    /// Exactly the same text (ordinal) wins; otherwise one entry equal after Norm (case, spaces); several such entries
    /// = -2 (ambiguous, never the first one).
    public static int ComboIndex(IReadOnlyList<string> items, string text)
    {
        for (int i = 0; i < items.Count; i++)
            if (items[i] == text) return i;
        var want = Norm(text);
        int hit = -1;
        for (int i = 0; i < items.Count; i++)
            if (items[i] != null && Norm(items[i]) == want) { if (hit >= 0) return -2; hit = i; }
        return hit;
    }

    /// Offsets of pszText and cchTextMax in LVITEMW: 64-bit 24/32 (pointer aligned to 8), 32-bit 20/24.
    /// mask, iItem, iSubItem, state, stateMask (offsets 0..19) are the same in both.
    public static (int text, int max) LvItemTextOffsets(bool wow64) => wow64 ? (20, 24) : (24, 32);

    /// Caption of an input field from the layout (rect = x, y, width, height): the nearest text to the left on the same
    /// line, otherwise the nearest text directly above (at most 30 px). The Win32 UIA proxy names a field after the
    /// preceding static in the tab order; that can be a help text to the right of it.
    public static string LabelFromLayout(double[] f, IEnumerable<(string name, double[] r)> texts)
    {
        var l = texts.Where(t => !string.IsNullOrWhiteSpace(t.name) && t.r != null && t.r.Length == 4 && t.r[2] > 0).ToList();
        double fy = f[1] + f[3] / 2;
        string best = null; double bestDx = double.MaxValue;
        foreach (var (name, r) in l)
        {
            double right = r[0] + r[2];
            if (right <= f[0] + 4 && fy >= r[1] - 2 && fy <= r[1] + r[3] + 2 && f[0] - right < bestDx) { bestDx = f[0] - right; best = name; }
        }
        if (best == null)
        {
            double bestDy = double.MaxValue;
            foreach (var (name, r) in l)
            {
                double bottom = r[1] + r[3];
                bool overlap = r[0] < f[0] + f[2] && r[0] + r[2] > f[0];
                if (overlap && bottom <= f[1] + 2 && f[1] - bottom < 30 && f[1] - bottom < bestDy) { bestDy = f[1] - bottom; best = name; }
            }
        }
        return best?.Trim().TrimEnd(':').Trim();
    }

    /// Window fingerprints (Uia.Signature): first line "C" = complete, "T" = cut off by time, then one line per element.
    /// A walk cut off by time ends at a different element each time; comparing whole strings then reported a "reaction"
    /// that did not happen (measured 25.11.2026 with a 120-row list). Compare only the part both walks saw.
    public static bool SignatureDiffers(string a, string b)
    {
        if (a == null || b == null) return false;
        if (a.StartsWith("C\n") && b.StartsWith("C\n")) return a != b;
        var la = a.Split('\n'); var lb = b.Split('\n');
        int n = Math.Min(la.Length, lb.Length) - 1;   // the last line of a cut-off walk may be incomplete
        for (int i = 1; i < n; i++) if (la[i] != lb[i]) return true;
        return false;
    }

    /// Window that can be an open WinForms menu (ToolStripDropDown): WinForms class, no title. The caller confirms the role.
    public static bool WinFormsMenuCandidate(string cls, string title) =>
        (cls ?? "").StartsWith("WindowsForms10.Window.", StringComparison.Ordinal) && string.IsNullOrEmpty(title);

    /// Menu entry as the user reads it: without the "&" accelerator marker ("&&" is a literal "&").
    public static string MenuText(string s) => (s ?? "").Replace("&&", "\u0001").Replace("&", "").Replace("\u0001", "&");

    /// Button that is clicked with WM_COMMAND(BN_CLICKED) posted to its parent instead of a UIA call. The message returns
    /// at once; UIA Invoke on a WinForms button runs the click handler inside the UIA call, and if the handler opens a
    /// modal dialog (MessageBox), the call does not return and UIA to the whole process times out until the dialog is
    /// closed (real case 01.12.2026, a restart tool: the confirmation box could not be read or answered).
    /// cls: window class, style: GWL_STYLE, uiaRole: UIA role of the element, null on the native path (no UIA).
    public static bool CommandButton(string cls, long style, string uiaRole)
    {
        int t = (int)(style & 0xF);
        if (cls == "Button") return t is 0 or 1 or 0xC or 0xD or 0xE or 0xF;   // push, default, split, command link
        if (cls != null && cls.StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase))
            // WinForms reflects BN_CLICKED to the button (OnClick). Check boxes and radio buttons share the class: with
            // UIA only role Button; without UIA push or owner-drawn (FlatStyle Standard draws itself: BS_OWNERDRAW).
            return uiaRole == null ? t is 0 or 1 or 0xB : uiaRole == "Button";
        return false;
    }

    /// Target of an act on a dialog button without UIA: name (as read, without "&"), name_contains or aid (control ID).
    /// At least one of them is needed; all given ones must match.
    public static bool NativeButtonMatch(string text, int ctlId, string name, string nameContains, string aid)
    {
        if (name == null && nameContains == null && aid == null) return false;
        if (name != null && Norm(text) != Norm(name)) return false;
        if (nameContains != null && !MenuText(text).Contains(nameContains, StringComparison.OrdinalIgnoreCase)) return false;
        if (aid != null && aid != ctlId.ToString()) return false;
        return true;
    }

    /// Working folder for launch: the program's folder if it exists and is not inside kraft's own installation
    /// (kraftRoot = folder above bin), otherwise System32.
    public static string LaunchDir(string exeDir, bool exists, string kraftRoot, string system32)
    {
        if (string.IsNullOrEmpty(exeDir) || !exists) return system32;
        var d = exeDir.TrimEnd('\\', '/') + "\\";
        var k = string.IsNullOrEmpty(kraftRoot) ? null : kraftRoot.TrimEnd('\\', '/') + "\\";
        if (k != null && d.StartsWith(k, StringComparison.OrdinalIgnoreCase)) return system32;
        return exeDir;
    }

    /// Show the layout label next to the UIA name only when it says something else.
    public static bool LabelDiffers(string label, string name) =>
        label != null && Norm(label) != Norm((name ?? "").Trim().TrimEnd(':'));

    /// Text for a date/time picker: "yyyy-MM-dd", "dd.MM.yyyy", each optionally with " HH:mm[:ss]", or only "HH:mm[:ss]".
    /// Date or time missing: taken from current (the control's value now). Null = not a valid date/time.
    public static DateTime? DateTimeValue(string text, DateTime current)
    {
        var t = (text ?? "").Trim().Replace('T', ' ');
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var st = System.Globalization.DateTimeStyles.None;
        foreach (var f in new[] { "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "d.M.yyyy HH:mm:ss", "d.M.yyyy HH:mm" })
            if (DateTime.TryParseExact(t, f, inv, st, out var dt)) return dt;
        foreach (var f in new[] { "yyyy-MM-dd", "d.M.yyyy" })
            if (DateTime.TryParseExact(t, f, inv, st, out var d)) return d.Date + current.TimeOfDay;
        foreach (var f in new[] { "H:mm:ss", "H:mm" })
            if (DateTime.TryParseExact(t, f, inv, st, out var tm)) return current.Date + tm.TimeOfDay;
        return null;
    }

    /// Mnemonic of a menu bar entry ("&Alarm" -> 'a', "&&" is a literal "&"); '\0' if none.
    public static char Mnemonic(string text)
    {
        var s = text ?? "";
        for (int i = 0; i < s.Length - 1; i++)
        {
            if (s[i] != '&') continue;
            if (s[i + 1] == '&') { i++; continue; }
            return char.ToLowerInvariant(s[i + 1]);
        }
        return '\0';
    }

    /// Top menu to open natively by its mnemonic: index into items (texts of the menu bar) whose normalized text is want
    /// and whose mnemonic no other entry shares (Windows would open the first one with that letter). -1 = use UIA.
    public static int BarMenuByMnemonic(IReadOnlyList<string> items, string want)
    {
        int hit = BarMenuByName(items, want);
        if (hit < 0) return -1;
        var m = Mnemonic(items[hit]);
        return m == '\0' || items.Count(x => Mnemonic(x) == m) != 1 ? -1 : hit;
    }

    /// Index of the only menu bar entry whose normalized text is want, -1 = missing or ambiguous.
    public static int BarMenuByName(IReadOnlyList<string> items, string want)
    {
        var w = Norm(want);
        var hits = Enumerable.Range(0, items.Count).Where(i => Norm(items[i]) == w).ToList();
        return hits.Count == 1 ? hits[0] : -1;
    }

    /// Effect of set_value/type after the value check:the value is in the field (changed) but nothing outside the
    /// field reacted. Win32 dialogs: "value_set" (before 0.6.0 "unchanged", which read as "nothing happened").
    public static string InputEffect(string effect, bool reacted, bool win32Input, bool sameAsBefore)
    {
        if (effect != "changed" || reacted) return effect;
        if (sameAsBefore) return "already";
        return win32Input ? "value_set" : effect;
    }

    /// Edge lines of a window image that are black although the window does not paint them: the thin border DWM draws
    /// around classic windows is not part of PrintWindow's image and comes back as (0,0,0) (measured 30.11.2026 on an
    /// MFC window: left, right and bottom line 96 to 100 % black, on screen the same line is gray 190).
    /// dark(side, i) = share of black pixels in line i (0 = outermost) of side 0 left, 1 top, 2 right, 3 bottom.
    /// Per side the outer run of lines that are at least 60 % black is trimmed (the title bar rows on the left and right
    /// line are painted, in a small dialog that is up to a third), if it is at most MaxBorder lines thick and the next
    /// line inwards has less than half the black share of the last trimmed one; a black area that continues inwards is
    /// content and stays. Never trims more than a quarter of the width or height. Returns {left, top, right, bottom}.
    public const int MaxBorder = 3;
    public static int[] EdgeTrim(Func<int, int, double> dark, int width, int height)
    {
        var t = new int[4];
        for (int side = 0; side < 4; side++)
        {
            int size = side % 2 == 0 ? width : height;
            int k = 0;
            while (k <= MaxBorder && k < size && dark(side, k) >= 0.6) k++;
            if (k == 0 || k > MaxBorder || k >= size || dark(side, k) * 2 >= dark(side, k - 1) || k * 4 > size) continue;
            t[side] = k;
        }
        return t;
    }

    /// Effect after an action whose own check found nothing: a button that copies to the clipboard (real case 30.11.2026:
    /// "copy password" reported "unchanged" and "do not blindly repeat" although it had worked). Only "unchanged" is
    /// turned into "clipboard_changed"; a seen effect stays.
    public static string ClipboardEffect(string effect, bool clipboardChanged) =>
        effect is "unchanged" or "silent" && clipboardChanged ? "clipboard_changed" : effect;

    /// Effect after invoke/toggle in web content when a dialog element (role dialog/alertdialog) appeared that was not
    /// there before (real case 09.12.2026: a switch opened "Turn on ...?", kraft said "unchanged"). Window changes win.
    public static string WebDialogEffect(string effect, bool newDialog) =>
        newDialog && effect is "unchanged" or "changed" or "already" ? "dialog_opened" : effect;

    /// Text of an edit control compared with the text that was set: rich edit controls return line breaks as "\r"
    /// (RichEdit 1.0 also as "\r\n"), the caller usually sends "\n" or "\r\n".
    public static bool SameText(string have, string want) =>
        have != null && want != null && NormLines(have) == NormLines(want);

    static string NormLines(string s) => s.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');

    /// act on an unresponsive program: keep waiting while the call's time allows (real case 30.11.2026: "Exit" right
    /// after a long save reported app_hung; 15 s later the same call worked).
    public static bool KeepWaitingHung(long waitedMs, int timeoutMs) => waitedMs + 500 < timeoutMs;

    public enum Signature { Valid, Unsigned, Invalid, Unknown }

    /// Passthrough: may the process serving the cua-driver pipe receive the agent's calls? null = yes,
    /// else the reason. The file name alone proves nothing (any program can be called cua-driver.exe): the process image
    /// must be the same file as the expected installation (sameFile: compared by file identity, because the installer
    /// links bin to a versioned folder and the process reports the resolved path), the process must run at least at
    /// requiredIntegrity (elevated for the elevated agent) under
    /// the agent's own account, and the file must carry a valid signature (unsigned only with "upstream_allow_unsigned").
    public static string UpstreamServer(string path, string expectedPath, bool sameFile, string ownerSid, string agentSid,
                                        int integrity, Signature sig, bool allowUnsigned, int requiredIntegrity = 0x3000)
    {
        if (path == null || expectedPath == null || !sameFile)
            return "Pipe server is not the expected cua-driver.exe (" + (path ?? "?") + ", expected " + (expectedPath ?? "?") +
                   "; config.json upstream_path)";
        // the elevated agent needs an elevated cua-driver; the unprivileged local mode one at its own level
        if (integrity < 0)
            return "the integrity level of cua-driver cannot be read (it runs elevated or as another account); " +
                   "run it at the agent's own level and under the agent's account";
        if (integrity < requiredIntegrity)
            return requiredIntegrity >= 0x3000 ? "cua-driver is not running elevated (integrity 0x" + integrity.ToString("X") + ")"
                : "cua-driver runs at a lower integrity level than the agent (integrity 0x" + integrity.ToString("X") + ")";
        if (ownerSid == null || agentSid == null || !string.Equals(ownerSid, agentSid, StringComparison.OrdinalIgnoreCase))
            return "cua-driver runs under another account (" + (ownerSid ?? "?") + ") than the agent (" + (agentSid ?? "?") + ")";
        if (sig == Signature.Unsigned)
            return allowUnsigned ? null : "cua-driver.exe is not signed (config.json upstream_allow_unsigned: true accepts unsigned builds)";
        if (sig != Signature.Valid) return "cua-driver.exe has no valid signature (" + sig + ")";
        return null;
    }

    /// Starter (kraft-start.exe): environment variables a non-elevated process could set via HKCU\Environment to load
    /// code into a .NET runtime (profilers, startup hooks, diagnostic ports, runtime settings). Removed before the
    /// elevated agent starts.
    public static bool StripRuntimeVar(string name) =>
        name != null && new[] { "CORECLR_", "COR_", "COMPLUS_", "DOTNET_" }.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    public enum KillVerdict { Kill, Exited, Refuse }

    /// kill: may the process started by launch be killed? A pid alone is not enough: after the process has ended,
    /// Windows can give the pid to another process. Safe is either the process handle from launch, still open (then
    /// the pid cannot be reused and the kill goes through that handle), or a start time equal to the one at launch.
    /// Start time unknown and no handle: refused (the old code killed whatever had the pid now).
    public static KillVerdict Kill(bool handleHeld, bool exited, DateTime startedAtLaunch, DateTime startedNow)
    {
        if (exited) return KillVerdict.Exited;
        bool known = startedAtLaunch != DateTime.MinValue && startedNow != DateTime.MinValue;
        if (known && startedNow != startedAtLaunch) return KillVerdict.Exited;
        return known || handleHeld ? KillVerdict.Kill : KillVerdict.Refuse;
    }

    // ------------------------------------------------------------ diff reads (read since)

    /// Marks the place of the ID in the text block of a node, so that the block can be compared without it.
    public const char IdMark = '\u0001';

    /// Identity keys of the nodes of one read (parents come before their children). A node with a UIA RuntimeId is
    /// identified by it ("r<rid>"); without one by its path: key of the parent + role + name + index among the earlier
    /// siblings with the same role and name. Keys are unique within the read (a repeated key gets "#2", "#3", ...).
    public static string[] NodeKeys(IReadOnlyList<(int parent, string rid, string role, string name)> nodes)
    {
        var keys = new string[nodes.Count];
        var seen = new HashSet<string>();
        var sibling = new Dictionary<string, int>();
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            string k;
            if (!string.IsNullOrEmpty(n.rid)) k = "r" + n.rid;
            else
            {
                var b = (n.parent >= 0 && n.parent < i ? keys[n.parent] : "") + "/" + n.role + ":" + n.name;
                sibling.TryGetValue(b, out var c);
                sibling[b] = c + 1;
                k = b + "[" + c + "]";
            }
            if (!seen.Add(k))
            {
                int d = 2;
                while (!seen.Add(k + "#" + d)) d++;
                k += "#" + d;
            }
            keys[i] = k;
        }
        return keys;
    }

    public enum DiffKind { Same, Changed, Added }
    /// One node of the new read: kind, and for Same/Changed the ID it keeps from the old snapshot.
    public record DiffEntry(string Key, DiffKind Kind, string OldId);
    /// A node of the old snapshot that is gone, with its old ID and block.
    public record DiffRemoved(string Key, string Id, string Content);
    public record DiffResult(DiffEntry[] Entries, List<DiffRemoved> Removed);

    /// Compares the new read with an old snapshot. old: nodes of the old snapshot in order (key, ID, block without ID);
    /// now: nodes of the new read in order (key, block without ID). Entries are in the order of now. A key that occurs
    /// more than once is matched once (the later ones count as new). Removed are in the order of the old snapshot.
    public static DiffResult DiffNodes(IReadOnlyList<(string key, string id, string content)> old, IReadOnlyList<(string key, string content)> now)
    {
        var byKey = new Dictionary<string, int>();
        for (int i = 0; i < old.Count; i++) byKey.TryAdd(old[i].key, i);
        var used = new HashSet<int>();
        var entries = new DiffEntry[now.Count];
        for (int i = 0; i < now.Count; i++)
        {
            if (byKey.TryGetValue(now[i].key, out var o) && used.Add(o))
                entries[i] = new DiffEntry(now[i].key, Comparable(old[o].content) == Comparable(now[i].content) ? DiffKind.Same : DiffKind.Changed, old[o].id);
            else entries[i] = new DiffEntry(now[i].key, DiffKind.Added, null);
        }
        var removed = new List<DiffRemoved>();
        for (int i = 0; i < old.Count; i++)
            if (!used.Contains(i)) removed.Add(new DiffRemoved(old[i].key, old[i].id, old[i].content));
        return new DiffResult(entries, removed);
    }

    /// Block content for the same/changed decision: without the read-progress marks "[+more children]" and "[not read]".
    /// They say how far this read got (time, depth), not what the element shows; with them, a node read one level
    /// deeper than last time counted as changed.
    public static string Comparable(string content) =>
        content.Replace(" [+more children]", "").Replace(" [not read]", "");

    /// The block of a node with its ID put in (the first mark).
    public static string WithId(string content, string id)
    {
        int i = content.IndexOf(IdMark);
        return i < 0 ? content : content.Remove(i, 1).Insert(i, id ?? "");
    }

    // ------------------------------------------------------------ verify

    /// What was read from the element a check is about (Value null: no value pattern; Secret: password field or a field
    /// a secret was written into; null flags: the element has no such state).
    public record CheckActual(bool Exists, bool Secret, string Name, string Value, bool? Enabled, string Toggle, bool? Selected, bool? Focused);
    public record CheckOutcome(bool Ok, string Actual, string Expected, string Reason);

    public static readonly string[] CheckKinds =
        { "exists", "value", "value_contains", "name", "enabled", "toggle", "selected", "focused", "window_open", "window_closed" };

    /// Longest value shown in "actual".
    public const int ActualMax = 200;

    static string Cut(string s) => s == null ? null : s.Length > ActualMax ? s[..ActualMax] + "…" : s;
    static string Yn(bool b) => b ? "true" : "false";

    /// Judges one condition of verify against what was read. kind is one of CheckKinds except the window kinds;
    /// expected is the wanted text ("true"/"false" for flags). Value comparisons on a secret field are refused with
    /// reason "secret_field" and say nothing about the value (no actual, no match result): otherwise a password could be
    /// guessed with repeated checks.
    public static CheckOutcome EvalCheck(string kind, string expected, CheckActual a)
    {
        if (kind == "exists")
        {
            bool want = expected == "true";
            return new(a.Exists == want, Yn(a.Exists), expected, a.Exists == want ? null : want ? "not_found" : "still_present");
        }
        if (!a.Exists) return new(false, null, expected, "not_found");
        switch (kind)
        {
            case "value":
            case "value_contains":
                if (a.Secret) return new(false, null, null, "secret_field");
                if (a.Value == null) return new(false, null, expected, "no_value");
                bool hit = kind == "value" ? a.Value == expected : a.Value.Contains(expected ?? "", StringComparison.Ordinal);
                return new(hit, Cut(a.Value), expected, hit ? null : "mismatch");
            case "name":
                bool nm = Norm(a.Name) == Norm(expected);
                return new(nm, Cut(a.Name), expected, nm ? null : "mismatch");
            case "enabled": return Flag(a.Enabled, expected, "no_state");
            case "selected": return Flag(a.Selected, expected, "no_selection_pattern");
            case "focused": return Flag(a.Focused, expected, "no_state");
            case "toggle":
                if (a.Toggle == null) return new(false, null, expected, "no_toggle_pattern");
                bool tg = string.Equals(a.Toggle, expected, StringComparison.OrdinalIgnoreCase);
                return new(tg, a.Toggle, expected, tg ? null : "mismatch");
            default: return new(false, null, expected, "bad_check");
        }
    }

    static CheckOutcome Flag(bool? actual, string expected, string missing) =>
        actual == null ? new(false, null, expected, missing)
                       : new(Yn(actual.Value) == expected, Yn(actual.Value), expected, Yn(actual.Value) == expected ? null : "mismatch");

    /// Window condition: matches = number of allowed top-level windows that fit the filter.
    public static CheckOutcome EvalWindowCheck(bool wantOpen, int matches) =>
        new(wantOpen ? matches > 0 : matches == 0, matches.ToString(), wantOpen ? "open" : "closed",
            wantOpen ? (matches > 0 ? null : "no_window") : (matches == 0 ? null : "still_open"));

    // ------------------------------------------------------------ allow by path (allow_paths)

    /// A path rule from allow_paths: fixed folder (Stem), optionally any depth below it (Deep, "**"), a file name
    /// pattern with * and ? (only in the file name), and whether launch {"path"} may start matching files.
    public record PathRule(string Pattern, string Stem, bool Deep, string FilePattern, bool Launch);

    /// Parses a rule; error = why it is refused (then null). Rules: absolute local path "X:\...", no UNC, no "." or
    /// "..", wildcards only in the file name (which must end in .exe), in the folder part only a single "**" as the
    /// last folder, below a fixed stem of at least one folder (never "C:\**\x.exe").
    public static PathRule ParsePathRule(string pattern, bool launch, out string error)
    {
        error = null;
        var p = (pattern ?? "").Replace('/', '\\').Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(p, @"^[A-Za-z]:\\"))
        { error = "must be an absolute local path (X:\\...), no UNC or relative path"; return null; }
        var parts = p.Split('\\');
        if (parts.Skip(1).Any(x => x.Length == 0 || x == "." || x == ".."))
        { error = "empty, '.' or '..' path segment"; return null; }
        if (p.IndexOfAny(new[] { '"', '<', '>', '|', ':' }, 2) >= 0) { error = "invalid character"; return null; }
        var file = parts[^1];
        var folders = parts[1..^1];
        if (!file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || file.Length < 5)
        { error = "the file name must end in .exe"; return null; }
        if (file.Contains("**")) { error = "'**' is only allowed as a folder"; return null; }
        bool deep = folders.Length > 0 && folders[^1] == "**";
        var fixedFolders = deep ? folders[..^1] : folders;
        if (fixedFolders.Any(x => x.IndexOfAny(new[] { '*', '?' }) >= 0))
        { error = "wildcards in the folder part are not allowed (only a single '**' as the last folder)"; return null; }
        if (fixedFolders.Length == 0) { error = "needs a fixed folder below the drive root"; return null; }
        var stem = parts[0].ToUpperInvariant() + "\\" + string.Join("\\", fixedFolders);
        return new PathRule(p, stem, deep, file, launch);
    }

    /// Full executable path matches the rule (case-insensitive, file name pattern with * and ?).
    public static bool PathMatch(PathRule r, string fullPath)
    {
        if (r == null || string.IsNullOrEmpty(fullPath) || fullPath.StartsWith(@"\\")) return false;
        if (fullPath.IndexOf(':', 2) >= 0 || fullPath.Contains('~')) return false;   // data streams; 8.3 short names (Setup~1.exe)
        var f = fullPath.Replace('/', '\\');
        int cut = f.LastIndexOf('\\');
        if (cut < 3) return false;
        var dir = f[..cut];
        var name = f[(cut + 1)..];
        if (dir.Split('\\').Any(x => x == "." || x == "..")) return false;
        bool dirOk = string.Equals(dir, r.Stem, StringComparison.OrdinalIgnoreCase)
            || (r.Deep && dir.StartsWith(r.Stem + "\\", StringComparison.OrdinalIgnoreCase));
        return dirOk && Glob(r.FilePattern, name);
    }

    /// * = any characters, ? = one character, case-insensitive, whole name.
    public static bool Glob(string pattern, string name)
    {
        var re = "^" + System.Text.RegularExpressions.Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, re, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
    }

    /// How strictly a file or folder is checked: Chain = the file and every folder from it up to the stem (no write of
    /// any kind for normal users); Ancestor = the stem's parent folders (no delete, rename or ACL change: they could
    /// otherwise swap the stem); Root = the drive root (no deleting children or ACL change; users may create folders and
    /// a data drive's root usually grants them "Modify" on itself, which cannot touch existing folders).
    public enum GuardLevel { Chain, Ancestor, Root }

    public static List<(string Path, GuardLevel Level)> GuardTargets(string fullPath, string stem)
    {
        var l = new List<(string, GuardLevel)> { (fullPath, GuardLevel.Chain) };
        var dir = fullPath[..fullPath.LastIndexOf('\\')];
        while (dir.Length > stem.Length) { l.Add((dir, GuardLevel.Chain)); dir = dir[..dir.LastIndexOf('\\')]; }
        l.Add((stem, GuardLevel.Chain));
        dir = stem;
        while (true)
        {
            int c = dir.LastIndexOf('\\');
            if (c <= 2) break;
            dir = dir[..c];
            l.Add((dir, GuardLevel.Ancestor));
        }
        l.Add((stem[..2] + "\\", GuardLevel.Root));
        return l;
    }

    /// Accounts that may write to protected folders: SYSTEM, Administrators, TrustedInstaller. CREATOR OWNER only stands
    /// for the owner (checked separately). Every other account (Users, Authenticated Users, Everyone, a named user, ...)
    /// counts as a normal user.
    public static bool TrustedSid(string sid) => sid is "S-1-5-18" or "S-1-5-32-544" or "S-1-3-0"
        or "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    /// Access mask bits a normal user must not hold. chain (file and folders up to the stem): write data/add file,
    /// append/add subfolder, delete child, delete, change ACL/owner, generic write/all. ancestor: only delete child,
    /// delete, change ACL/owner, generic all (C:\ lets every user create new folders, that does not touch existing ones).
    /// Chain also forbids write attributes / extended attributes (enough to set a reparse point on a file).
    public static bool UnsafeMask(uint mask, GuardLevel level)
    {
        const uint WriteData = 0x2, Append = 0x4, WriteEa = 0x10, DeleteChild = 0x40, WriteAttr = 0x100, Delete = 0x10000,
            WriteDac = 0x40000, WriteOwner = 0x80000, GenericAll = 0x10000000, GenericWrite = 0x40000000;
        uint bad = DeleteChild | WriteDac | WriteOwner | GenericAll;
        if (level != GuardLevel.Root) bad |= Delete;
        if (level == GuardLevel.Chain) bad |= WriteData | Append | WriteEa | WriteAttr | GenericWrite;
        return (mask & bad) != 0;
    }

    /// Verdict for one file or folder: null = protected, else the reason. aces: allow entries that apply to the object
    /// itself (inherit-only entries left out); deny entries are ignored (stricter).
    public static string GuardVerdict(string ownerSid, IEnumerable<(string Sid, uint Mask)> aces, GuardLevel level, bool reparse)
    {
        if (reparse) return "is a link (reparse point)";
        if (ownerSid != null && !TrustedSid(ownerSid)) return "owned by " + ownerSid;
        foreach (var (sid, mask) in aces)
            if (!TrustedSid(sid) && UnsafeMask(mask, level)) return sid + " may " + (level == GuardLevel.Chain ? "write" : "delete or change") + " it";
        return null;
    }

    /// Tie-break for a selector that matches several elements: a name like "Close" also matches the title bar's own button.
    /// inTitleBar[i] = candidate i is a descendant of a TitleBar element. Exactly one candidate outside the title bar:
    /// its index; otherwise -1 (stay ambiguous, never guess). All candidates in the title bar are not decided here either.
    public static int PreferOutsideTitleBar(IReadOnlyList<bool> inTitleBar)
    {
        int pick = -1;
        for (int i = 0; i < inTitleBar.Count; i++)
        {
            if (inTitleBar[i]) continue;
            if (pick >= 0) return -1;
            pick = i;
        }
        return inTitleBar.Count > 1 ? pick : -1;
    }

    /// Hint for an invoke without detected effect. A Win32 button reached by WM_COMMAND(BN_CLICKED) may ignore it (MFC
    /// buttons without handler, custom-drawn UIs whose buttons all have control ID 0): suggest action click then.
    public static string UnchangedHint(string action, string method, int ctlId)
    {
        if (action != "invoke") return "State not as expected: check with read";
        var h = "No effect detected. Do not blindly repeat: check with read; if needed, act with fallback:\"auto\" (BM_CLICK/DoDefaultAction)";
        if (method != null && method.StartsWith("WM_COMMAND"))
            h += ctlId == 0
                ? "; this button has control ID 0 (custom-drawn UI): WM_COMMAND cannot reach it, use action click (mouse messages to the window under the element's centre)"
                : "; or action click (mouse messages to the window under the element's centre) if the program ignores BN_CLICKED";
        return h;
    }

    // ------------------------------------------------------------ findings of 2026-12-14

    public const string GeckoClass = "MozillaWindowClass";

    /// The lock on a window after a timed-out call can end: the call has returned and the program answers again.
    public static bool EndCooldown(bool workerAlive, Func<bool> answers) => !workerAlive && answers();

    /// Name of the launch entry that starts exactly this program without arguments, or null.
    public static string LaunchNameFor(IReadOnlyDictionary<string, string[]> launch, string path) =>
        launch.Where(kv => kv.Value.Length == 1 && string.Equals(kv.Value[0], path, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Key).FirstOrDefault();

    /// Local mode: a launch name that is the bare file name of a Windows program (notepad.exe) or snap-in
    /// (certmgr.msc) starts it from the system folders without a launch entry, if its process is allowed (mmc.exe for
    /// a snap-in). Returns the command, or null with the reason. find: file name -> full path in System32 or the Windows
    /// folder, or null.
    public static string[] SystemLaunch(string name, Func<string, string> find, Func<string, bool> allowed, out string why)
    {
        why = null;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(new[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' }) >= 0 || name.StartsWith('.'))
        { why = "not a bare file name"; return null; }
        bool msc = name.EndsWith(".msc", StringComparison.OrdinalIgnoreCase);
        if (!msc && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) { why = "only .exe and .msc names start without a launch entry"; return null; }
        var host = msc ? "mmc.exe" : name;
        if (!allowed(host)) { why = host + " is not in allow"; return null; }
        var full = find(name);
        if (full == null) { why = name + " is not in the Windows system folders"; return null; }
        if (!msc) return new[] { full };
        var mmc = find("mmc.exe");
        if (mmc == null) { why = "mmc.exe not found"; return null; }
        return new[] { mmc, full };
    }

    static readonly HashSet<string> Modifiers = new(StringComparer.OrdinalIgnoreCase)
        { "ctrl", "control", "alt", "shift", "win", "windows", "cmd", "command", "meta", "super", "option" };

    /// Key combination with a modifier that is posted to the window instead of sent as real input.
    public static bool PostedChord(IReadOnlyList<string> keys, string deliveryMode) =>
        keys != null && keys.Count > 1 && keys.Any(Modifiers.Contains) && !string.Equals(deliveryMode, "foreground", StringComparison.OrdinalIgnoreCase);

    /// invoke on an element that only has the ExpandCollapse pattern: 1 = expanded, a click collapses it.
    public static bool InvokeCollapses(int expandState) => expandState == 1;

    /// Children shown per node when the caller gave no max_children: the default limit is meant for lists and web
    /// content; a Win32 window or dialog has all its controls as direct children.
    public static int DefaultKids(string role, bool hasHwnd, int max) =>
        hasHwnd && (role is "Window" or "Pane" or "Group") ? Math.Max(max, 200) : max;

    /// Appends the rows visible after scrolling down to the rows collected so far. The overlap is the longest run at the
    /// end of rows that the new rows start with: by runtime ID and text if that fits (rows with equal texts), else by
    /// text (recycled elements). Returns the number of new rows; gap: no overlap, rows may be missing in between.
    public static int MergeRows(List<(string rid, string text)> rows, IReadOnlyList<(string rid, string text)> next, out bool gap)
    {
        gap = false;
        if (next.Count == 0) return 0;
        int overlap(Func<(string rid, string text), (string rid, string text), bool> same)
        {
            for (int k = Math.Min(rows.Count, next.Count); k > 0; k--)
            {
                int j = 0;
                while (j < k && same(rows[rows.Count - k + j], next[j])) j++;
                if (j == k) return k;
            }
            return 0;
        }
        int o = overlap((a, b) => a.rid != null && a.rid == b.rid && a.text == b.text);
        if (o == 0) o = overlap((a, b) => a.text == b.text);
        gap = o == 0 && rows.Count > 0;
        for (int i = o; i < next.Count; i++) rows.Add(next[i]);
        return next.Count - o;
    }

    // ------------------------------------------------------------ console input (act type without target)

    public static bool IsConsoleClass(string cls) => cls is "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS";

    /// Key for one character written into a console input buffer. Enter/line break/tab have a fixed virtual key; for all
    /// others vk = 0 and scan = true: the caller asks VkKeyScan (Win32) for the key code.
    public static (ushort vk, char ch, bool scan) ConsoleKey(char c) => c switch
    {
        '\r' or '\n' => (0x0D, '\r', false),
        '\t' => (0x09, '\t', false),
        _ => (0, c, true),
    };

    /// Chooses the console client among the candidates (pid, exe name): the only one, or the one named by pid.
    /// error: "no_client", "ambiguous" or "bad_pid" (pid is not a candidate); null when chosen.
    public static (int pid, string error) PickConsoleClient(IReadOnlyList<(int pid, string exe)> candidates, int? pid)
    {
        if (pid != null) return candidates.Any(c => c.pid == pid.Value) ? (pid.Value, null) : (0, "bad_pid");
        if (candidates.Count == 0) return (0, "no_client");
        return candidates.Count == 1 ? (candidates[0].pid, null) : (0, "ambiguous");
    }

    /// Hosts of the console in a Windows Terminal that are not the program in the tab.
    public static bool IsConsoleHostProcess(string exe) =>
        string.Equals(exe, "OpenConsole.exe", StringComparison.OrdinalIgnoreCase) || string.Equals(exe, "conhost.exe", StringComparison.OrdinalIgnoreCase);

    /// Last non-empty lines of the screen text (right-trimmed), at most n.
    public static List<string> ConsoleTail(IEnumerable<string> lines, int n) =>
        lines.Select(l => l.TrimEnd()).Where(l => l.Length > 0).TakeLast(n).ToList();

    // ------------------------------------------------------------ fast GUI (verify modes, compact read, after_read, batch, wait any)

    /// Verify mode for act: "full" (default), "fast" (skip close-grace and reaction polling), "none" (fire and return).
    /// Returns null for an unknown value.
    public static string ParseVerifyMode(string mode) =>
        string.IsNullOrEmpty(mode) ? "full" :
        mode.ToLowerInvariant() switch { "full" => "full", "fast" => "fast", "events" => "events", "none" => "none", _ => null };

    /// verify as given by the caller: a string (full|fast|none) or a boolean (true = full, false = none).
    /// Returns null for an unknown value.
    public static string ParseVerifyArg(string str, bool? flag) =>
        flag is bool b ? (b ? "full" : "none") : ParseVerifyMode(str);

    /// Silence (ms) that ends an effect wait early as "unchanged" when WinEvent hooks are active (0: never, wait the
    /// whole budget). An explicitly chosen fast gives up after 250 ms; full, and the fast that batch fast:true implies,
    /// after one second without any event of the program or of a top-level window. Before fallback "auto" there is no
    /// early end: its second path would act a second time on an effect that is only late.
    public const int FastQuietMs = 250, FullQuietMs = 1000;
    public static int QuietMs(string verifyMode, bool chosen, string fallback) =>
        fallback == "auto" ? 0 : verifyMode == "fast" && chosen ? FastQuietMs : verifyMode is "fast" or "full" ? FullQuietMs : 0;

    /// The close grace after a content change (full) may end early: the program raised events since the action started,
    /// and for at least 150 ms after the change was seen there was no object event and no top-level window event, and
    /// it answers, so no window is about to close. The grace itself must have run that long: the last event may be
    /// older than the change (it can date from before the walk that found it).
    public const int GraceQuietMs = 150;
    public static bool GraceQuiet(long graceMs, long sinceProcessEventMs, long sinceWindowEventMs) =>
        graceMs >= GraceQuietMs && sinceProcessEventMs >= GraceQuietMs && sinceWindowEventMs >= GraceQuietMs;

    /// The silence limit an act call really uses. 0 (wait the whole verify_ms) without an own event hook, before
    /// fallback "auto" and in modes without signatures; requested (quiet_ms) 0 or less also means 0. A requested value
    /// is at least QuietFloorMs: a few milliseconds of silence say nothing about a program.
    public const int QuietFloorMs = 100, QuietCeilMs = 15000;
    public static int EffectiveQuietMs(bool ownEvents, string verifyMode, int? requested, bool chosen, string fallback)
    {
        if (!ownEvents || fallback == "auto" || verifyMode is not ("fast" or "full")) return 0;
        int q = requested ?? QuietMs(verifyMode, chosen, fallback);
        return q <= 0 ? 0 : Math.Clamp(q, QuietFloorMs, QuietCeilMs);
    }

    /// Rows and columns of a Win32 list view that go into a window signature (read natively: cell texts and the check
    /// box state of each row).
    public const int SigListRows = 120, SigListCols = 16;

    /// Modes that compare the window content before and after the action (bounded UIA walks). "events" does not read the
    /// window at all: it only listens to the program's own accessibility events.
    public static bool UsesSignatures(string verifyMode) => verifyMode is "full" or "fast";

    /// verify events: silence (ms) after the action that counts as "silent", and the default budget when verify_ms is not given.
    public const int EventsQuietMs = 250;
    public const int EventsDefaultVerifyMs = 1000;

    /// Verdict of verify events for an action without a checkable target state. events: object events of the program
    /// since just before the action. "reacted" once a burst has settled (or the budget is over), "silent" when nothing
    /// came for EventsQuietMs and no top-level window moved either; null = keep waiting.
    /// "reacted" says that the program answered, not what changed: nothing is read from the window.
    public static string EventsVerdict(long events, long sinceLastEventMs, long elapsedMs, long sinceWindowEventMs, bool budgetOver) =>
        events > 0 ? (sinceLastEventMs >= EventSettleMs || budgetOver ? "reacted" : null)
        : budgetOver || (elapsedMs >= EventsQuietMs && sinceWindowEventMs >= EventsQuietMs) ? "silent" : null;

    /// Whether a batch may keep the targets it resolved so far after this step. Reading tools change nothing; an act keeps
    /// them only when it found that nothing happened (unchanged, already, silent). Every other outcome drops them, also
    /// the ones where nobody looked (sent, reacted): the next step searches again and reports a selector that became
    /// ambiguous instead of acting on the element it matched before. busy: the program did not answer until the end of
    /// the wait, so "unchanged" only means that nobody could look.
    public static bool BatchKeepsTargets(string tool, string effect, bool busy = false) =>
        tool is "read" or "find" or "verify" or "windows"
        || (tool == "act" && !busy && effect is "unchanged" or "already" or "silent");

    /// A Chromium window shows no web content and the desktop has not been composed for this long: the display is
    /// probably off (Chromium then treats the window as occluded), so read/find wake it once.
    public const long WebWakeComposeAgeMs = 5000;

    /// Time budget (ms) of one window signature walk in the effect check. fast keeps it short: a slow provider (MMC list
    /// proxies, about 1 s for a full walk) would otherwise cost more than the whole quiet wait; a cut-off signature is
    /// compared on its common prefix.
    public static int SigBudgetMs(string verifyMode) => verifyMode == "fast" ? 400 : 1200;

    /// Settle time (ms) after the last object event of the program before the window is looked at again
    /// (events come in bursts; the state is complete only after the burst).
    public const int EventSettleMs = 40;

    /// Whether a program has been silent long enough to call the action's effect "unchanged" early: no object event of
    /// its process and no top-level window event for quietMs, and at least quietMs since the action.
    public static bool QuietEnough(long elapsedMs, long sinceProcessEventMs, long sinceWindowEventMs, int quietMs) =>
        quietMs > 0 && elapsedMs >= quietMs && sinceProcessEventMs >= quietMs && sinceWindowEventMs >= quietMs;

    /// Extra time after a content change to see whether the window closes right after (e.g. a Save dialog).
    /// Skipped in fast mode so wizard steps do not pay 350 ms on every click.
    public static int CloseGraceMs(string verifyMode) => verifyMode == "fast" ? 0 : 350;

    /// Whether set_value/type looks for a reaction outside the field: up to ReactMs, or until the program has been silent for
    /// ReactQuietMs (filters and validations that run a moment after the last key do so within 400 ms).
    public const int ReactMs = 800, ReactQuietMs = 400;
    public static bool CheckReaction(string verifyMode) => verifyMode == "full";

    /// How long (ms) the window is watched after a menu closed whose command has shown nothing yet: dialogs of slow programs
    /// appear late (real case 26.11.2026; 0.7 s before 0.6.2 was too short).
    public const int MenuQuietMs = 1500;

    /// Silence (ms) after which an entry that is still collapsed will not open by Expand any more.
    public const int NoMenuQuietMs = 400;

    /// Time (ms) for one look at the window content around a menu command.
    public const int MenuLookMs = 200;

    /// Roles that change with an open menu itself, so they say nothing about its command: the menu and its entries, and with
    /// a Win32 menu the status bar, which explains the highlighted entry (MFC, MMC).
    public static bool ChangesWithMenu(string role, bool win32Menu) =>
        role is "Menu" or "MenuBar" or "MenuItem" || (win32Menu && role == "StatusBar");

    /// Adaptive sleep (ms) inside WaitEffect: starts quick for snappy Win32 dialogs, backs off for slow ones.
    public static int EffectPollMs(long elapsedMs) => elapsedMs < 120 ? 15 : elapsedMs < 350 ? 30 : elapsedMs < 1000 ? 60 : 100;

    /// Adaptive sleep (ms) for short native Win32 state polls (BM_CLICK, list selection, popup appearance).
    public static int FastPollMs(long elapsedMs) => elapsedMs < 150 ? 15 : 40;

    /// Roles that only live inside lists/tables/headers and should skip the list-skipping first pass of Search().
    /// General control roles (Edit, CheckBox, Text, ...) search outside lists first so a dialog with a large list
    /// does not walk thousands of list rows just to check uniqueness; stage 2 still descends into lists if needed.
    public static bool DirectListSearchRole(string role) =>
        string.Equals(role, "ListItem", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "DataItem", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(role, "HeaderItem", StringComparison.OrdinalIgnoreCase);

    /// Whether act needs a before-action child-process snapshot (only used when invoke/click/extension finds no effect).
    public static bool NeedsChildProcessSnapshot(string action, string verifyMode, bool isExtension) =>
        verifyMode != "none" && (action is "invoke" or "click" || isExtension);

    /// Whether act can skip the post-action BuildUpdatedCache refresh on the target element.
    public static bool SkipPostTargetRefresh(string verifyMode, string effect, bool pendingCall) =>
        pendingCall || verifyMode is "none" or "events" || effect == "window_closed";

    /// Container roles whose direct children can safely be fetched in one FindAllBuildCache(TreeScope_Children) COM call
    /// instead of N+1 GetFirstChild/GetNextSibling calls. Excludes potentially large containers (List, DataGrid, Table,
    /// Tree, TreeItem, Document, Custom) so bounded traversal caps are always respected.
    public static bool BatchChildrenRole(string role) => role is
        "Window" or "Pane" or "Group" or "Tab" or "MenuBar" or "TitleBar" or "ToolBar"
        or "ComboBox" or "StatusBar" or "Header" or "ScrollBar" or "Menu";

    /// Containers inside web content whose direct children are fetched in one FindAllBuildCache(TreeScope_Children) call.
    /// Lists, tables, trees and grids stay excluded: they can hold thousands of rows that the bounded walk must not fetch.
    /// Document and Custom are batched too, but Chromium hides generic divs, so a flat page can hang thousands of children
    /// directly below them and one batch call is bounded only by the UIA transaction timeout: such a container is
    /// remembered after its first batch (IsFlatBatch) and walked child by child from then on; a failed batch also falls
    /// back to the walk.
    public static bool BatchDocChildrenRole(string role) => role is "Document" or "Group" or "Pane" or "Custom" or "Header" or "ToolBar" or "Tab" or "StatusBar";

    /// Web container roles that can be flat (thousands of direct children).
    public static bool MayBeFlat(string role) => role is "Document" or "Custom" or "Group" or "Pane";

    /// A batch returned far more children than the walk shows: walk this container child by child next time.
    public static bool IsFlatBatch(int children, int kidMax) => children > Math.Max(160, 4 * kidMax);

    /// Leaves known from their context, which IsLeafElement cannot see: a menu item whose ExpandCollapse state is
    /// LeafNode (3, no submenu), a button of a window's title bar (minimize/maximize/close), and check boxes and radio
    /// buttons in web content (their children are presentational by ARIA, Chromium exposes none). Saves one
    /// GetFirstChild call into the program per such element.
    public static bool IsLeafInContext(string role, string parentRole, bool inDoc, int expandState) =>
        (role == "MenuItem" && expandState == 3)
        || (role == "Button" && parentRole == "TitleBar")
        || (inDoc && role is "CheckBox" or "RadioButton");

    /// Elements guaranteed to have no meaningful child controls in UIA (avoids wasted GetFirstChild COM calls).
    /// Covers universal UIA leaf roles and classic Win32/WinForms leaf classes (never WPF/Web buttons or TabItems).
    public static bool IsLeafElement(string role, string cls)
    {
        if (role is "Text" or "Image" or "Thumb" or "Separator" or "ProgressBar") return true;
        if (string.IsNullOrEmpty(cls)) return false;
        if (cls.Equals("Static", StringComparison.OrdinalIgnoreCase)
            || cls.Equals("Edit", StringComparison.OrdinalIgnoreCase)
            || cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase))
            return true;
        if (role is "Button" or "CheckBox" or "RadioButton" && IsButtonClass(cls))
            return true;
        return false;
    }

    /// Whether a top-level window class uses Win32 dialog control IDs as UIA AutomationIds.
    /// Excludes Chromium, WinForms, WPF and UWP frames where numeric AutomationIds are not Win32 control IDs.
    public static bool AllowsWin32AidFastPath(string winClass) =>
        !string.IsNullOrEmpty(winClass)
        && winClass != "Chrome_WidgetWin_1"
        && !winClass.StartsWith("WindowsForms10.", StringComparison.OrdinalIgnoreCase)
        && !winClass.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase)
        && !winClass.StartsWith("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase);

    /// Parses a positive canonical Win32 dialog control ID (1..65535) from a selector's aid string.
    public static bool TryParseWin32ControlId(string aid, out int id)
    {
        id = 0;
        return !string.IsNullOrEmpty(aid) && aid.Length <= 5 && int.TryParse(aid, out id)
            && id > 0 && id <= 65535 && id.ToString() == aid;
    }

    /// Minimum gap (ms) between full window signature walks inside WaitEffect.
    public static int SigIntervalMs(long elapsedMs, string verifyMode) =>
        verifyMode == "fast" ? (elapsedMs < 600 ? 120 : 200) : (elapsedMs < 600 ? 180 : 320);

    /// Adaptive sleep (ms) between retries in Ready().
    public static int ReadyPollMs(long elapsedMs) => elapsedMs < 600 ? 80 : elapsedMs < 2000 ? 150 : 300;

    /// Adaptive sleep (ms) in wait: faster for the first second, then 250 ms.
    public static int WaitPollMs(long elapsedMs) => elapsedMs < 1000 ? 100 : 250;

    /// Mode for after_read: null (disabled), "auto", "diff", "tree", "compact", "visual", "auto_visual", or "invalid".
    public static string ParseAfterRead(string mode) =>
        string.IsNullOrEmpty(mode) ? null :
        mode.ToLowerInvariant() switch
        {
            "auto" => "auto", "diff" => "diff", "tree" => "tree", "compact" => "compact",
            "visual" => "visual", "auto_visual" => "auto_visual", _ => "invalid",
        };

    /// Whether after_read should emit a full tree instead of a diff: always for tree/compact, or in auto mode when
    /// there is no previous snapshot or at least 60 % of the current nodes are new/changed (wizard page turn).
    public static bool AfterReadFullTree(string mode, bool hadSnapshot, int totalNodes, int added, int changed) =>
        mode is "tree" or "compact" || (mode == "auto" && (!hadSnapshot || totalNodes <= 0 || (added + changed) * 100 >= totalNodes * 60));

    static readonly HashSet<string> CompactInteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "CheckBox", "RadioButton", "Edit", "ComboBox", "List", "ListItem", "DataItem",
        "Tree", "TreeItem", "Tab", "TabItem", "Hyperlink", "MenuItem", "Slider", "Spinner",
        "SplitButton", "Document", "ProgressBar", "DataGrid", "Table",
    };

    /// Whether a node stays in read with compact:true: root, interactive controls, elements with interactive patterns
    /// or a value, and non-empty Text elements; layout containers (Pane, Group, Image, TitleBar, ...) are omitted.
    public static bool CompactKeep(string role, string name, bool isRoot, bool hasInteractivePattern, bool hasValue)
    {
        if (isRoot) return true;
        if (CompactInteractiveRoles.Contains(role ?? "")) return true;
        if (hasInteractivePattern || hasValue) return true;
        if (string.Equals(role, "Text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(name)) return true;
        return false;
    }

    /// Flattened indentation depth for each node in a compact read: counts only kept ancestors.
    public static int[] CompactDepths(IReadOnlyList<int> parents, IReadOnlyList<bool> kept)
    {
        var depths = new int[parents.Count];
        for (int i = 0; i < parents.Count; i++)
        {
            int d = 0, p = parents[i];
            while (p >= 0 && p < i)
            {
                if (kept[p]) d++;
                p = parents[p];
            }
            depths[i] = d;
        }
        return depths;
    }

    /// Core tools allowed inside a server-side batch call (no nested batch, no screenshots, no recorder control).
    public static readonly HashSet<string> BatchAllowedTools = new(StringComparer.Ordinal)
        { "windows", "read", "find", "act", "menu", "wait", "verify", "close", "launch", "kill" };

    /// Tools in a batch that inherit the top-level default "window" argument when they omit their own.
    public static readonly HashSet<string> BatchWindowTools = new(StringComparer.Ordinal)
        { "read", "find", "act", "menu", "wait", "verify", "close" };

    /// Default verify mode for a batch step: when batch fast:true is set, intermediate act steps (before the last act)
    /// default to "fast" unless the step explicitly set verify or the next step targets window:"opened" (which needs
    /// the post-change grace window to catch a newly opened modal dialog). A trailing set_value/type step also uses
    /// "fast" in fast batches to skip the 800 ms outside-field reaction polling.
    public static string BatchStepVerify(string tool, bool batchFast, int stepIndex, int lastActIndex, bool stepHasVerify,
                                         bool nextUsesOpened = false, string action = null) =>
        batchFast && tool == "act" && !stepHasVerify && !nextUsesOpened
        && (stepIndex < lastActIndex || (stepIndex == lastActIndex && action is "set_value" or "type")) ? "fast" : null;

    /// Total time budget (ms) for a batch: sum of step budgets, clamped to [10000, maxMs].
    public static int BatchBudget(IEnumerable<int> stepBudgets, int maxMs = 300_000)
    {
        long sum = 5000;
        foreach (var b in stepBudgets) sum += Math.Max(0, b);
        return (int)Math.Clamp(sum, 10_000, maxMs);
    }

    /// Validates one entry of wait.any: exactly one condition key must be set. Returns its kind or null.
    public static string WaitAnyKind(bool hasElement, bool hasWindowOpened, bool hasWindowClosed, bool hasChanged)
    {
        int n = (hasElement ? 1 : 0) + (hasWindowOpened ? 1 : 0) + (hasWindowClosed ? 1 : 0) + (hasChanged ? 1 : 0);
        if (n != 1) return null;
        if (hasElement) return "element";
        if (hasWindowOpened) return "window_opened";
        if (hasWindowClosed) return "window_closed";
        return "changed";
    }

    // ------------------------------------------------------------ allowlist wildcards (allow / deny)

    /// Case-insensitive glob match supporting '*' (any sequence) and '?' (any single char), iterative O(n*m).
    public static bool WildcardMatch(string pattern, string text)
    {
        if (string.IsNullOrEmpty(pattern) || text == null) return false;
        int p = 0, t = 0, star = -1, match = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' || char.ToLowerInvariant(pattern[p]) == char.ToLowerInvariant(text[t])))
            { p++; t++; }
            else if (p < pattern.Length && pattern[p] == '*')
            { star = p++; match = t; }
            else if (star >= 0)
            { p = star + 1; t = ++match; }
            else return false;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    public static bool HasWildcard(string s) => s != null && (s.Contains('*') || s.Contains('?'));

    /// Validates a process name or wildcard pattern for "allow". Plain names are always accepted; wildcard patterns
    /// must keep at least 2 literal characters in the base name (before the last '.') so a profile cannot smuggle in
    /// "*" or "*.exe" (use allow_all: true in config.json instead).
    public static bool ValidAllowPattern(string pattern, out string error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(pattern)) { error = "empty entry"; return false; }
        if (!HasWildcard(pattern)) return true;
        if (pattern.Contains('\\') || pattern.Contains('/')) { error = "allow pattern must be a file name, not a path (use allow_paths)"; return false; }
        int dot = pattern.LastIndexOf('.');
        var stem = dot > 0 ? pattern[..dot] : pattern;
        int literals = stem.Count(c => c != '*' && c != '?' && c != '.');
        if (literals < 2)
        {
            error = "wildcard pattern '" + pattern + "' is too broad (needs at least 2 literal characters before the extension; use allow_all: true in config.json)";
            return false;
        }
        return true;
    }

    /// Win32 or WinForms native edit / button / combo box class names (avoid 1-2 s UIA COM fallbacks on WinForms controls).
    public static bool IsEditClass(string cls) =>
        string.Equals(cls, "Edit", StringComparison.OrdinalIgnoreCase) ||
        (cls != null && cls.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase));

    public static bool IsButtonClass(string cls) =>
        string.Equals(cls, "Button", StringComparison.OrdinalIgnoreCase) ||
        (cls != null && cls.StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase));

    public static bool IsComboBoxClass(string cls) =>
        cls != null && cls.Contains("ComboBox", StringComparison.OrdinalIgnoreCase);

    public static bool IsReadOnlyEdit(string cls, long style) =>
        (style & 0x800 /* ES_READONLY */) != 0 &&
        (IsEditClass(cls) || (cls != null && cls.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase)));

    /// Parse a numeric value for UIA RangeValuePattern using invariant culture (no locale-dependent
    /// decimal/thousands separators, so "1,2" is rejected rather than silently parsed as 12). Rejects NaN/infinity.
    public static double? RangeValue(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
    }

    /// Whether a read-back RangeValue matches the requested value within a small floating-point tolerance.
    public static bool SameRangeValue(double current, double target) =>
        double.IsFinite(current) && double.IsFinite(target) &&
        Math.Abs(current - target) <= Math.Max(1e-6, Math.Abs(target) * 1e-6);

    /// Whether a ToolError from Search() during wait/wait.any is a permanent selector error that should fail
    /// immediately instead of polling until timeout.
    public static bool WaitFailFast(string code) => code is "ambiguous_within" or "bad_args" or "not_allowed";

    static readonly HashSet<string> ContainerRoles = new()
    {
        "Window", "Pane", "Document", "Group", "List", "Tree", "Table", "DataGrid",
        "Menu", "MenuBar", "ToolBar", "Tab", "StatusBar", "TitleBar", "ScrollBar",
    };

    /// Whether a role represents a structural container rather than a leaf or item control.
    public static bool IsContainerRole(string role) => role != null && ContainerRoles.Contains(role);

    /// Whether an element exposes an interactive UIA pattern (so find does not walk up for invokable_ancestor).
    public static bool IsInteractive(bool hasInvoke, bool hasToggle, bool hasExpand, bool hasSelItem, bool hasValue, bool hasRange) =>
        hasInvoke || hasToggle || hasExpand || hasSelItem || hasValue || hasRange;

    /// Whether an ancestor role stops the upward search for an invokable_ancestor hint.
    public static bool StopsAncestorWalk(string role) =>
        role is "Window" or "Document" or "Menu" or "MenuBar" or "List" or "Tree" or "Table" or "DataGrid";

    /// Whether an ancestor element is a useful clickable/selectable target to suggest for a non-interactive hit.
    public static bool IsInvokableAncestor(string role, bool hasInvoke, bool hasToggle, bool hasExpand, bool hasSelItem) =>
        !IsContainerRole(role) && (hasInvoke || hasToggle || hasExpand || hasSelItem);

    /// Lightweight element metadata sampled during a selector walk for not_found diagnostic hints.
    public record NearElem(int Index, string Role, string Name, string Aid);

    static List<string> NearTokens(string text)
    {
        var norm = Norm(text);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = new List<string>();
        int start = -1;
        for (int i = 0; i <= norm.Length; i++)
        {
            bool alnum = i < norm.Length && char.IsLetterOrDigit(norm[i]);
            if (alnum && start < 0) start = i;
            else if (!alnum && start >= 0)
            {
                if (i - start >= 2)
                {
                    var tok = norm[start..i];
                    if (seen.Add(tok)) tokens.Add(tok);
                }
                start = -1;
            }
        }
        return tokens;
    }

    /// Rank diagnostic suggestions when a name/name_contains selector (without aid) finds no match:
    /// - AidMatches: exact case-insensitive aid equals the query (same role first).
    /// - Closest: token-overlap matches (same role when wantRole is set), excluding AidMatches.
    ///   Exact token = 1.0, prefix match of at least 4 characters = 0.8 (handles inflected word forms
    ///   without language-specific stemming). Requires Dice-like score >= 0.45 and a match of length >= 3.
    public static (List<int> AidMatches, List<int> Closest) RankNearMatches(
        IReadOnlyList<NearElem> items, string wantName, string wantContains, string wantRole,
        int maxAid = 3, int maxClosest = 2)
    {
        var aidOut = new List<int>();
        var closeOut = new List<int>();
        var query = !string.IsNullOrWhiteSpace(wantName) ? wantName : wantContains;
        if (items == null || items.Count == 0 || string.IsNullOrWhiteSpace(query)) return (aidOut, closeOut);

        var qTrim = query.Trim();
        var aidCands = new List<(int idx, bool sameRole, int order)>();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (string.IsNullOrEmpty(it.Aid)) continue;
            if (!string.Equals(it.Aid, qTrim, StringComparison.OrdinalIgnoreCase)) continue;
            bool same = wantRole != null && string.Equals(it.Role, wantRole, StringComparison.OrdinalIgnoreCase);
            aidCands.Add((it.Index, same, i));
        }
        var aidSet = new HashSet<int>();
        foreach (var a in aidCands.OrderByDescending(x => x.sameRole).ThenBy(x => x.order).Take(Math.Max(0, maxAid)))
        {
            aidOut.Add(a.idx);
            aidSet.Add(a.idx);
        }

        var qTokens = NearTokens(query);
        if (qTokens.Count == 0 || maxClosest <= 0) return (aidOut, closeOut);

        var closeCands = new List<(int idx, double score, int exact, int nameLen, int order)>();
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (aidSet.Contains(it.Index) || string.IsNullOrWhiteSpace(it.Name)) continue;
            if (wantRole != null && !string.Equals(it.Role, wantRole, StringComparison.OrdinalIgnoreCase)) continue;
            var cTokens = NearTokens(it.Name);
            if (cTokens.Count == 0) continue;

            var qUsed = new bool[qTokens.Count];
            var cUsed = new bool[cTokens.Count];
            double weight = 0;
            int exact = 0;
            int maxLen = 0;

            for (int qi = 0; qi < qTokens.Count; qi++)
            {
                for (int ci = 0; ci < cTokens.Count; ci++)
                {
                    if (cUsed[ci] || qTokens[qi] != cTokens[ci]) continue;
                    qUsed[qi] = true;
                    cUsed[ci] = true;
                    weight += 1.0;
                    exact++;
                    if (qTokens[qi].Length > maxLen) maxLen = qTokens[qi].Length;
                    break;
                }
            }
            for (int qi = 0; qi < qTokens.Count; qi++)
            {
                if (qUsed[qi] || qTokens[qi].Length < 4) continue;
                int bestCi = -1;
                int bestMin = 0;
                for (int ci = 0; ci < cTokens.Count; ci++)
                {
                    if (cUsed[ci] || cTokens[ci].Length < 4) continue;
                    if (!qTokens[qi].StartsWith(cTokens[ci], StringComparison.Ordinal) &&
                        !cTokens[ci].StartsWith(qTokens[qi], StringComparison.Ordinal)) continue;
                    int minL = Math.Min(qTokens[qi].Length, cTokens[ci].Length);
                    if (minL > bestMin) { bestMin = minL; bestCi = ci; }
                }
                if (bestCi >= 0)
                {
                    qUsed[qi] = true;
                    cUsed[bestCi] = true;
                    weight += 0.8;
                    if (bestMin > maxLen) maxLen = bestMin;
                }
            }

            double score = 2.0 * weight / (qTokens.Count + cTokens.Count);
            if (score >= 0.45 && maxLen >= 3)
                closeCands.Add((it.Index, score, exact, it.Name.Length, i));
        }

        foreach (var c in closeCands
            .OrderByDescending(x => x.score)
            .ThenByDescending(x => x.exact)
            .ThenBy(x => x.nameLen)
            .ThenBy(x => x.order)
            .Take(maxClosest))
        {
            closeOut.Add(c.idx);
        }

        return (aidOut, closeOut);
    }
}

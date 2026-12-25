using System.Text.Json.Nodes;

namespace Kraft;

class Win
{
    public IntPtr H;
    public int Pid;
    public string Proc, Title, Cls;
    /// Full executable path (null for foreign processes), for path rules.
    public string Image;
    bool? allowed;
    public bool Allowed => allowed ??= Config.AllowedPid(Pid, Proc, Image);
    public Native.RECT R;
    public IntPtr Owner;
    public bool Min, Hung, Fg;
    /// Process could not be opened (SYSTEM, other account, higher integrity) or is gone: name from the snapshot.
    public bool Foreign;
    public uint Dpi;
    public bool IsMenu => Cls == "#32768";

    public bool CannotOperate => DecideWins.IsForeign(!Foreign, Foreign ? -1 : Native.Integrity(Pid), Native.OwnIntegrity());

    /// owner and the flags only when they apply: the object is part of nearly every answer.
    public JsonObject ToJson()
    {
        var o = new JsonObject
        {
            ["hwnd"] = (long)H, ["pid"] = Pid, ["process"] = Proc, ["title"] = Title, ["class"] = Cls,
            ["rect"] = new JsonArray(R.Left, R.Top, R.Right - R.Left, R.Bottom - R.Top),
        };
        if (Owner != IntPtr.Zero) o["owner"] = (long)Owner;
        foreach (var (flag, on) in new[] { ("menu", IsMenu), ("minimized", Min), ("hung", Hung), ("foreground", Fg), ("foreign", CannotOperate) })
            if (on) o[flag] = true;
        o["dpi"] = Dpi;
        o["monitor_dpi"] = Native.MonitorDpi(H);
        o["dpi_awareness"] = Native.Awareness(H) switch { 0 => "unaware", 1 => "system", 2 => "per_monitor", _ => "?" };
        return o;
    }
}

/// Top-level windows without helper windows (OLEChannelWnd, IME, 0x0, invisible, cloaked).
static partial class Wins
{
    /// Set by the worker thread: the most recently resolved window of the running call (for the lock after a timeout,
    /// without the client thread having to enumerate windows itself).
    [ThreadStatic] public static long[] Holder;
    static readonly HashSet<string> HelperClasses = new(StringComparer.OrdinalIgnoreCase)
    { "OleMainThreadWndClass", "IME", "MSCTFIME UI", "GDI+ Hook Window Class", "tooltips_class32", "Shell_TrayWnd",
      "Progman", "WorkerW", "Windows.UI.Core.CoreWindow" };
    static readonly HashSet<string> HelperTitles = new() { "OLEChannelWnd", "Default IME", "MSCTFIME UI", "GDI+ Window" };

    static Win TryBuildWin(IntPtr h, IntPtr fg)
    {
        if (!Native.IsWindowVisible(h) || Native.Cloaked(h)) return null;
        Native.GetWindowRect(h, out var r);
        if (r.Right - r.Left <= 0 || r.Bottom - r.Top <= 0) return null;
        var cls = Native.Class(h);
        var title = Native.Text(h);
        if (HelperClasses.Contains(cls) || HelperTitles.Contains(title)) return null;
        var pid = Native.Pid(h);
        return new Win
        {
            H = h, Pid = pid, Proc = Native.ProcName(pid, out var opened, out var image), Image = image, Foreign = !opened, Title = title, Cls = cls, R = r,
            Owner = Native.GetWindow(h, Native.GW_OWNER), Min = Native.IsIconic(h), Hung = Native.IsHungAppWindow(h),
            Fg = h == fg, Dpi = Native.GetDpiForWindow(h),
        };
    }

    /// Direct lookup for a numeric top-level hwnd without enumerating every window on the desktop.
    public static Win TryFromHwnd(IntPtr h)
    {
        if (h == IntPtr.Zero || !Native.IsWindow(h)) return null;
        if (((long)Native.GetWindowLongPtr(h, -16) & 0x40000000L /* WS_CHILD */) != 0) return null;
        if (Native.GetAncestor(h, 2 /* GA_ROOT */) != h) return null;
        var w = TryBuildWin(h, Native.GetForegroundWindow());
        if (w != null)
            lock (seen) { if (seen.Count > 4000) seen.Clear(); seen[(long)w.H] = (w.Proc, w.Title); }
        return w;
    }

    public static List<Win> All()
    {
        var list = new List<Win>();
        var fg = Native.GetForegroundWindow();
        Native.EnumWindows((h, _) =>
        {
            if (TryBuildWin(h, fg) is Win w) list.Add(w);
            return true;
        }, IntPtr.Zero);
        lock (seen)
        {
            if (seen.Count > 4000) seen.Clear();
            foreach (var x in list) seen[(long)x.H] = (x.Proc, x.Title);
        }
        return list;
    }

    /// Visible top-level windows of a single process (skips other processes before DWM/text/OpenProcess queries).
    public static List<Win> ForPid(int pid)
    {
        var list = new List<Win>();
        var fg = Native.GetForegroundWindow();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.Pid(h) != pid) return true;
            if (TryBuildWin(h, fg) is Win w) list.Add(w);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// Incremental diff against a prior Wins.All() snapshot: avoids DWM/text/class/OpenProcess work on already-known
    /// windows and only builds Win metadata for newly appeared handles.
    public static void PollDiff(List<Win> before, HashSet<IntPtr> beforeSet, out List<Win> opened, out List<Win> closed)
    {
        var op = new List<Win>();
        var present = new HashSet<IntPtr>();
        var fg = Native.GetForegroundWindow();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            if (beforeSet.Contains(h))
            {
                if (!Native.Cloaked(h))
                {
                    Native.GetWindowRect(h, out var r);
                    if (r.Right - r.Left > 0 && r.Bottom - r.Top > 0) present.Add(h);
                }
                return true;
            }
            if (TryBuildWin(h, fg) is Win w)
            {
                op.Add(w);
                present.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        if (op.Count > 0)
            lock (seen)
            {
                if (seen.Count > 4000) seen.Clear();
                foreach (var x in op) seen[(long)x.H] = (x.Proc, x.Title);
            }
        opened = op;
        closed = before.Where(x => !present.Contains(x.H)).ToList();
    }

    /// Process and title of windows seen earlier: when a program replaces its window (closes it and opens a new one with
    /// the same title, as a configuration wizard did on every page change), window_not_found names the new one.
    static readonly Dictionary<long, (string Proc, string Title)> seen = new();

    public static string Norm(string s)
    {
        return Decide.Norm(s);
    }

    static Win ResolveHwnd(long hv)
    {
        if (TryFromHwnd((IntPtr)hv) is Win fast) return Check(fast);
        var all = All();
        var w = all.FirstOrDefault(x => (long)x.H == hv);
        if (w != null) return Check(w);
        var extra = new JsonObject { ["windows_now"] = Listing(all, 12) };
        var msg = "Window " + hv + " not found (anymore)";
        (string Proc, string Title) old;
        bool known;
        lock (seen) known = seen.TryGetValue(hv, out old);
        if (known)
        {
            var same = all.Where(x => !x.IsMenu && string.Equals(x.Proc, old.Proc, StringComparison.OrdinalIgnoreCase) && x.Title == old.Title && x.Allowed).ToList();
            if (same.Count > 0)
            {
                extra["replaced_by"] = new JsonArray(same.Select(x => (JsonNode)(long)x.H).ToArray());
                extra["selector"] = new JsonObject { ["process"] = old.Proc, ["title"] = old.Title };
                msg += "; the program replaced it with a new window of the same title (" + string.Join(", ", same.Select(x => (long)x.H)) +
                       "): address it as window {\"process\":\"" + old.Proc + "\",\"title\":\"" + old.Title + "\"}, which is resolved again on every call";
            }
        }
        throw new ToolError("window_not_found", msg, extra);
    }

    /// Window from args.window (number = hwnd, or object with hwnd/title/title_contains/process/class/pid).
    public static Win Resolve(JsonNode spec)
    {
        if (spec == null) throw new ToolError("bad_args", "window missing (hwnd or {title|title_contains|process|class|pid})");
        if (spec is JsonValue v)
            return ResolveHwnd(Decide.ArgLong(v) ?? throw new ToolError("bad_args", "window must be a window handle (hwnd) or an object " +
                "like {\"title_contains\":\"...\"} or {\"process\":\"...\"}, got " + Decide.ArgKind(v)));
        if (spec is not JsonObject o) throw J.Bad("window", "a window handle (hwnd) or an object", spec);
        o.CheckWindow();
        if (Decide.ArgLong(o["hwnd"]) is long hwnd) return ResolveHwnd(hwnd);
        var all = All();
        // Filter by cheap metadata fields before evaluating x.Allowed (which may check allow_paths ACLs or allow_children process trees).
        IEnumerable<Win> c = all;
        string title = o.Str("title"), tc = o.Str("title_contains"), proc = o.Str("process"), cls = o.Str("class");
        if (o["pid"] != null) { int pid = o.Int("pid", 0); c = c.Where(x => x.Pid == pid); }
        if (proc != null) c = c.Where(x => string.Equals(x.Proc, proc, StringComparison.OrdinalIgnoreCase));
        if (cls != null) c = c.Where(x => x.Cls == cls);
        var untitled = c;
        if (title != null) c = c.Where(x => Norm(x.Title) == Norm(title));
        if (tc != null) c = c.Where(x => x.Title.Contains(tc, StringComparison.OrdinalIgnoreCase));
        var m = c.Where(x => !x.IsMenu && x.Allowed).ToList();
        if (m.Count == 1) return Check(m[0]);
        if (m.Count == 0)
        {
            // only for a process selector (by title this would leak titles of non-allowed windows)
            var hid = proc != null ? HiddenMatches(all, proc) : new JsonArray();
            if (hid.Count > 0)
                throw new ToolError("not_allowed", "Matching window belongs to a process outside the allowlist: " + AllowHint(hid),
                    new JsonObject { ["hidden_matches"] = hid });
            var extra = new JsonObject { ["windows_now"] = Listing(all, 12) };
            var msg = "no matching window";
            if (Closest(untitled.Where(x => !x.IsMenu && x.Allowed).ToList(), title ?? tc) is { Count: > 0 } near)
            {
                // the title changed since the caller saw it (a management console puts the selected node into its title)
                extra["closest_windows"] = Listing(near, 3);
                msg += "; closest_windows have a similar title: address one by hwnd, or by the constant part of the title with title_contains";
            }
            throw new ToolError("window_not_found", msg, extra);
        }
        throw new ToolError("ambiguous_window", m.Count + " windows match, specify hwnd",
            new JsonObject { ["candidates"] = Listing(m, 12) });
    }

    /// Windows whose title resembles the one asked for, best first. Only allowed windows go in: no other title leaves the machine.
    static List<Win> Closest(List<Win> ws, string title) =>
        Decide.RankNearMatches(ws.Select((x, i) => new Decide.NearElem(i, "", x.Title, "")).ToList(), title, null, null, maxClosest: 3)
            .Closest.Select(i => ws[i]).ToList();

    public static Win Check(Win w)
    {
        if (Holder != null) Holder[0] = (long)w.H;
        if (!w.Allowed)
        {
            var one = HiddenDetail(new List<Win> { w }, null);
            var reason = one.Count > 0 ? (string)one[0]["reason"] : (Config.IsDenied(w.Proc) ? DecideWins.ReasonDenied : DecideWins.ReasonNotAllowed);
            var msg = reason == DecideWins.ReasonDenied
                ? "Process " + w.Proc + " is blocked by \"deny\" in the kraft configuration on the machine"
                : "Process " + w.Proc + " is not in the allowlist. " + AllowHint(one);
            throw new ToolError("not_allowed", msg, new JsonObject { ["process"] = w.Proc, ["reason"] = reason });
        }
        // allowed, but another account or a higher integrity level (e.g. an installer's custom action running as SYSTEM):
        // Windows blocks input and UI Automation from the agent (UIPI); say so instead of failing with unclear errors
        if (w.CannotOperate)
            throw new ToolError("foreign_integrity", DecideWins.ForeignMessage(w.Proc, Server.Elevated),
                new JsonObject { ["process"] = w.Proc, ["reason"] = DecideWins.ReasonForeign, ["agent_elevated"] = Server.Elevated,
                                 ["hint"] = DecideWins.ForeignHint(Server.Elevated) });
        return w;
    }

    /// Non-allowed windows of the named process (process name and count only, never titles).
    public static JsonArray HiddenMatches(List<Win> all, string proc) => HiddenDetail(all, proc);

    /// Hidden (non-allowed, non-menu) windows per process with a reason: name, count, reason, never titles.
    /// Reason other_account_or_higher_integrity: kraft cannot operate the process even if it is allowed (UIPI).
    public static JsonArray HiddenDetail(List<Win> all, string proc, int max = 20)
    {
        int own = Native.OwnIntegrity();
        var ws = all.Where(x => !x.Allowed && !x.IsMenu && (proc == null || string.Equals(x.Proc, proc, StringComparison.OrdinalIgnoreCase)))
            .Select(x => new DecideWins.HiddenWin(x.Proc, !x.Foreign, x.Foreign ? -1 : Native.Integrity(x.Pid), Config.IsDenied(x.Proc)));
        return new JsonArray(DecideWins.GroupHidden(ws, own, max)
            .Select(g => (JsonNode)new JsonObject { ["process"] = g.Proc, ["windows"] = g.Windows, ["reason"] = g.Reason }).ToArray());
    }

    public static string AllowHint(JsonArray hid)
    {
        var names = string.Join(", ", hid.Select(x => "\"" + (string)x["process"] + "\""));
        var hint = hid.All(x => (string)x["reason"] == DecideWins.ReasonDenied)
            ? names + " is explicitly blocked by \"deny\" in config.json or a profile config.d\\*.json on the machine"
            : Server.Local
            ? "add " + names + " (or a wildcard like \"*setup*.exe\") to --allow in the MCP client's server arguments or to \"allow\" in " +
              Path.Combine(Config.Dir, "config.json") + " (read again on the next call, no restart). The agent runs " +
              (Server.Elevated ? "elevated" : "unprivileged: programs started \"as administrator\" cannot be operated (UIPI)")
            : "add " + names + " (or a wildcard like \"*setup*.exe\") to \"allow\" in config.json or a profile config.d\\*.json on the machine " +
               "(only changeable elevated; read again on the next call, no restart), or enable allow_children/allow_all in config.json, or add an allow_paths rule. " +
               "The agent runs elevated, so elevated programs (installers) can be operated once they are allowed";
        if (hid.Any(x => (string)x["reason"] == DecideWins.ReasonForeign))
            hint += ". Note: a process marked other_account_or_higher_integrity runs as another account or at a higher integrity " +
                    "level than the agent (" + (Server.Elevated ? "e.g. SYSTEM" : "e.g. started as administrator") + "); allowing it does not help, kraft cannot operate it (UIPI)";
        return hint;
    }

    public static JsonArray Listing(IEnumerable<Win> ws, int max)
    {
        var a = new JsonArray();
        foreach (var w in ws.Where(x => x.Allowed).Take(max)) a.Add(w.ToJson());
        return a;
    }
}

class ToolError : Exception
{
    public string Code;
    public JsonObject Extra;
    public ToolError(string code, string msg, JsonObject extra = null) : base(msg) { Code = code; Extra = extra; }
}

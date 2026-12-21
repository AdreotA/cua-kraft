using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

/// Configuration lives only on the Windows machine (not changeable via MCP), in the program folder that only admins can write:
/// <root>\<instance>\config.json (one level above bin), plus profiles <root>\<instance>\config.d\*.json.
/// Log: <root>\<instance>\logs\agent.log. Examples and rules: examples/, CUSTOMIZING.md.
/// { "instance": "cua-kraft", "allow": ["mmc.exe", ...], "idle_minutes": 15, "desktop_capture": true,
///   "upstream_pipe": "cua-driver", "upstream_timeout_ms": 180000, "passthrough": true, "passthrough_deny": ["kill_app"],
///   "launch": { "eventvwr": ["C:\\Windows\\System32\\mmc.exe", "eventvwr.msc"], ... } }
/// instance determines the pipe (\\.\pipe\<instance>), the scheduled task (<instance>-agent) and the mutex. This lets two
/// instances (e.g. production and test) run side by side, each with its own program folder.
/// Profiles (config.d, alphabetical, after config.json) may only extend or tighten: add to allow and launch,
/// add to passthrough_deny, own sections for extensions (Config.Sections). allow_paths (off by default, any file may add
/// rules): programs allowed by path and file name pattern, e.g. "C:\\Tools\\**\\Setup*.exe" or
/// {"path": "...", "launch": true}; a rule only counts while its folders cannot be changed by normal users (PathGuard).
/// The files are read again before a call when one of them changed (no agent restart). Core switches
/// (instance, upstream_*, passthrough, desktop_capture, idle_minutes, uia_*) are read only from config.json.
static class Config
{
    /// Program folder (one level above bin), writable only by administrators: config and log live here
    /// so the elevated agent never writes into the user profile (junction/symlink attacks).
    /// Only tests change it (tests/Kraft.Tests compiles Config.cs into its own assembly); not for extensions.
    public static string Dir { get; internal set; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    public static HashSet<string> Allow = new(StringComparer.OrdinalIgnoreCase);
    /// Wildcard process name patterns from "allow" (e.g. "*setup*.exe").
    public static List<string> AllowPatterns = new();
    /// Explicitly blocked process names and wildcard patterns ("deny"): always take precedence over allow, allow_paths,
    /// allow_children and allow_all. Profiles in config.d may only add entries, never remove them.
    public static HashSet<string> Deny = new(StringComparer.OrdinalIgnoreCase);
    public static List<string> DenyPatterns = new();
    /// Core-only (config.json): allow all processes except those in "deny" (blocklist mode for lab/test VMs).
    public static bool AllowAll;
    /// Core-only (config.json): automatically allow child processes spawned by an allowed or launched process (unless denied).
    public static bool AllowChildren;
    public static Dictionary<string, string[]> Launch = new(StringComparer.OrdinalIgnoreCase);
    /// Extra allow entries from the command line of the local MCP mode (kraft.exe mcp --allow a.exe,b.exe), merged into
    /// "allow" on every load like an entry of config.json (deny still wins).
    public static List<string> ExtraAllow = new();
    /// Path rules (allow_paths) that passed parsing and the stem check, and the refused ones with their reason.
    public static List<Decide.PathRule> AllowPaths = new();
    public static List<(string Rule, string Reason)> AllowPathsIgnored = new();
    /// launch entries that were skipped because an earlier file defines the same name differently, with the reason.
    public static List<(string Rule, string Reason)> LaunchIgnored = new();
    /// Stem check for allow_paths at load time (set by the agent to PathGuard.CheckStem; null in tests = no check).
    public static Func<string, string> StemCheck;
    /// Full image path of a process for path rules (set by the agent; null in tests).
    public static Func<int, string> ImagePath;
    /// Protection check of a matched file (set by the agent to PathGuard.Check; null in tests = refuse).
    public static Func<string, string, bool, string> FileCheck;
    /// Ancestor chain (parent, grandparent, ...) of a pid for allow_children (set by the agent; null in tests).
    public static Func<int, List<(int pid, string exe)>> Ancestors;
    /// Whether a pid was started by kraft's own launch tool (set by the agent; null in tests).
    public static Func<int, bool> IsLaunchedPid;
    public static int IdleMinutes = 15;
    public static uint UiaConnectionMs = 2000, UiaTransactionMs = 3000;
    public static string Instance = "cua-kraft";
    public static string UpstreamPipe = "cua-driver";
    /// Full path the process serving the upstream pipe must have (default: the per-user installation of cua-driver),
    /// and whether an unsigned cua-driver.exe is accepted (default: no, release builds are signed).
    public static string UpstreamPath;
    public static bool UpstreamAllowUnsigned;
    public static string UpstreamPathOrDefault => UpstreamPath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Cua", "cua-driver", "bin", "cua-driver.exe");
    public static int UpstreamTimeoutMs = 180_000;
    public static bool DesktopCapture = true;
    /// Action recorder (tool record): allowed on this machine (default yes). Recordings contain window images.
    public static bool Recording = true;
    /// Passthrough to cua-driver: on/off and a list of blocked tool names. Passed-through tools are NOT subject to the
    /// kraft allowlist (cua-driver operates on all windows), which is why it can be switched off on the machine.
    public static bool Passthrough = true;
    /// Value of passthrough when config.json does not set it (the local mode sets false before loading: an unprivileged
    /// server should not wait for a cua-driver pipe nobody asked for).
    public static bool PassthroughDefault = true;
    /// Default deny list (applies when config.json has no passthrough_deny): start/kill processes, read/write the clipboard
    /// (password managers copy passwords there), read/write the driver configuration, installations.
    public static readonly string[] PassDenyDefault =
        { "kill_app", "launch_app", "clipboard_read", "clipboard_write", "get_config", "set_config", "install_extension", "install_ffmpeg" };
    public static HashSet<string> PassDeny = new(PassDenyDefault, StringComparer.OrdinalIgnoreCase);
    public static string TaskName => Instance + "-agent";
    static readonly System.Text.RegularExpressions.Regex NameRe = new("^[a-z0-9][a-z0-9-]{0,39}$");

    /// All files read, in order (config.json first, then config.d\*.json), for Sections and the log.
    public static List<(string file, JsonObject json)> Files = new();
    static readonly string[] CoreOnly = { "instance", "upstream_pipe", "upstream_timeout_ms", "desktop_capture", "recording", "passthrough",
                                          "upstream_path", "upstream_allow_unsigned", "idle_minutes", "uia_connection_ms", "uia_transaction_ms",
                                          "allow_all", "allow_children" };

    /// Reads config.json and config.d into local values first and publishes them at the end, so a call running in
    /// parallel with a reload sees either the old or the new configuration, never a mix (and a file that cannot be
    /// read changes nothing). Keys missing from config.json fall back to their defaults.
    public static void Load() => Load(false);

    /// reload: instance and upstream_pipe keep their values (they name the pipe and the task; a change needs a restart).
    static void Load(bool reload)
    {
        var path = Path.Combine(Dir, "config.json");
        var sig = Signature();
        var files = new List<(string file, JsonObject json)>();
        var allow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allowPatterns = new List<string>();
        var deny = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var denyPatterns = new List<string>();
        var launch = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        var passDeny = new HashSet<string>(PassDenyDefault, StringComparer.OrdinalIgnoreCase);
        var allowPaths = new List<Decide.PathRule>();
        var ignored = new List<(string, string)>();
        var launchIgnored = new List<(string, string)>();
        string instance = Instance, upstreamPipe = UpstreamPipe, upstreamPath = null;
        bool allowUnsigned = false, desktopCapture = true, recording = true, passthrough = PassthroughDefault, allowAll = false, allowChildren = false;
        int upstreamTimeout = 180_000, idle = 15;
        uint uiaConn = 2000, uiaTrans = 3000;
        if (File.Exists(path))   // without a file nothing is allowed
        {
            var j = JsonNode.Parse(File.ReadAllText(path));
            files.Add(("config.json", j as JsonObject ?? throw new InvalidDataException("config.json: not a JSON object")));
            var dDir = Path.Combine(Dir, "config.d");
            if (Directory.Exists(dDir))
                foreach (var f in Directory.GetFiles(dDir, "*.json").OrderBy(x => Path.GetFileName(x), StringComparer.Ordinal))
                {
                    var name = "config.d/" + Path.GetFileName(f);
                    if (JsonNode.Parse(File.ReadAllText(f)) is not JsonObject po) throw new InvalidDataException(name + ": not a JSON object");
                    foreach (var k in CoreOnly)
                        if (po.ContainsKey(k)) throw new InvalidDataException(name + ": '" + k + "' is only allowed in config.json");
                    files.Add((name, po));
                }
            if (j?["instance"] is JsonNode inst)
            {
                var n = inst.GetValue<string>();
                if (!NameRe.IsMatch(n)) throw new InvalidDataException("config.json: instance '" + n + "' invalid (a-z, 0-9, -)");
                instance = n;
            }
            if (j?["upstream_pipe"] is JsonNode up)
            {
                var n = up.GetValue<string>();
                if (!NameRe.IsMatch(n)) throw new InvalidDataException("config.json: upstream_pipe '" + n + "' invalid");
                upstreamPipe = n;
            }
            if (j?["upstream_path"] is JsonNode upath)
            {
                var n = upath.GetValue<string>();
                if (!System.Text.RegularExpressions.Regex.IsMatch(n, @"^[A-Za-z]:\\[^*?""<>|]+\.exe$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    throw new InvalidDataException("config.json: upstream_path '" + n + "' must be the full path of an .exe (e.g. C:\\Tools\\cua-driver.exe)");
                upstreamPath = n;
            }
            if (j?["upstream_allow_unsigned"] is JsonNode uau) allowUnsigned = uau.GetValue<bool>();
            if (j?["upstream_timeout_ms"] is JsonNode ut) upstreamTimeout = Math.Clamp(ut.GetValue<int>(), 5000, 600_000);
            if (j?["desktop_capture"] is JsonNode dc) desktopCapture = dc.GetValue<bool>();
            if (j?["recording"] is JsonNode rec) recording = rec.GetValue<bool>();
            if (j?["passthrough"] is JsonNode pt) passthrough = pt.GetValue<bool>();
            if (j?["allow_all"] is JsonNode aa) allowAll = aa.GetValue<bool>();
            if (j?["allow_children"] is JsonNode ac) allowChildren = ac.GetValue<bool>();
            if (j?["passthrough_deny"] is JsonArray pd)
            {
                passDeny = new(StringComparer.OrdinalIgnoreCase);   // an explicit list replaces the default list (even [])
                foreach (var d in pd) passDeny.Add(d.GetValue<string>());
            }
            if (instance == upstreamPipe) throw new InvalidDataException("config.json: instance and upstream_pipe must not be equal");
            // profiles add to the deny list (only tighten, never loosen)
            foreach (var (_, po) in files.Skip(1))
                if (po["passthrough_deny"] is JsonArray pdx) foreach (var d in pdx) passDeny.Add(d.GetValue<string>());
            foreach (var (fname, fo) in files)
                foreach (var a in fo["allow"]?.AsArray() ?? new JsonArray())
                {
                    var entry = a.GetValue<string>();
                    if (!Decide.ValidAllowPattern(entry, out var perr))
                        throw new InvalidDataException(fname + ": allow: " + perr);
                    if (Decide.HasWildcard(entry)) allowPatterns.Add(entry);
                    else allow.Add(entry);
                }
            foreach (var (fname, fo) in files)
                foreach (var d in fo["deny"]?.AsArray() ?? new JsonArray())
                {
                    var entry = d.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(entry)) throw new InvalidDataException(fname + ": deny: empty entry");
                    if (Decide.HasWildcard(entry)) denyPatterns.Add(entry);
                    else deny.Add(entry);
                }
            foreach (var (fname, fo) in files)
                foreach (var r in fo["allow_paths"]?.AsArray() ?? new JsonArray())
                {
                    string pat; bool lch = false;
                    if (r is JsonObject ro)
                    {
                        pat = (string)ro["path"] ?? throw new InvalidDataException(fname + ": allow_paths entry without \"path\"");
                        lch = (bool?)ro["launch"] ?? false;
                    }
                    else pat = r.GetValue<string>();
                    var rule = Decide.ParsePathRule(pat, lch, out var err);
                    if (rule == null) { ignored.Add((fname + ": " + pat, err)); continue; }
                    if (StemCheck?.Invoke(rule.Stem) is string bad) { ignored.Add((fname + ": " + pat, bad)); continue; }
                    allowPaths.Add(rule);
                }
            if (j?["idle_minutes"] is JsonNode im) idle = im.GetValue<int>();
            if (j?["uia_connection_ms"] is JsonNode cm) uiaConn = cm.GetValue<uint>();
            if (j?["uia_transaction_ms"] is JsonNode tm) uiaTrans = tm.GetValue<uint>();
            foreach (var (fname, fo) in files)
                if (fo["launch"] is JsonObject lo)
                    foreach (var kv in lo)
                    {
                        var cmd = kv.Value.AsArray().Select(x => x.GetValue<string>()).ToArray();
                        if (!launch.TryGetValue(kv.Key, out var first)) launch[kv.Key] = cmd;
                        // A name defined twice must not take the whole agent down (two profiles that both start the same
                        // setup program): the first definition stays, a different second one is reported.
                        else if (!first.SequenceEqual(cmd, StringComparer.OrdinalIgnoreCase))
                            launchIgnored.Add((fname + ": launch '" + kv.Key + "'", "already defined in an earlier file with another command, that one is used"));
                    }
        }
        foreach (var entry in ExtraAllow)
        {
            if (!Decide.ValidAllowPattern(entry, out var perr)) throw new InvalidDataException("--allow: " + perr);
            if (Decide.HasWildcard(entry)) allowPatterns.Add(entry);
            else allow.Add(entry);
        }
        // publish: each field is one reference/value write; the sets are complete before they become visible
        Files = files; Allow = allow; AllowPatterns = allowPatterns; Deny = deny; DenyPatterns = denyPatterns;
        AllowAll = allowAll; AllowChildren = allowChildren;
        Launch = launch; PassDeny = passDeny; AllowPaths = allowPaths; AllowPathsIgnored = ignored; LaunchIgnored = launchIgnored;
        if (!reload) { Instance = instance; UpstreamPipe = upstreamPipe; }
        UpstreamPath = upstreamPath; UpstreamAllowUnsigned = allowUnsigned;
        UpstreamTimeoutMs = upstreamTimeout; DesktopCapture = desktopCapture; Recording = recording; Passthrough = passthrough;
        IdleMinutes = idle; UiaConnectionMs = uiaConn; UiaTransactionMs = uiaTrans;
        loadedSig = sig;
    }

    /// Configuration extension point: all values of a section from config.json and the profiles, in load order.
    /// Extensions (agent/ext) read their settings only through this, e.g. Config.Sections("redact").
    public static IEnumerable<(string file, JsonNode value)> Sections(string key) =>
        Files.Where(f => f.json[key] != null).Select(f => (f.file, f.json[key]));

    public static bool IsDenied(string proc) =>
        !string.IsNullOrEmpty(proc) && (Deny.Contains(proc) || DenyPatterns.Any(p => Decide.WildcardMatch(p, proc)));

    static bool MatchesAllowName(string proc) =>
        !string.IsNullOrEmpty(proc) && (Allow.Contains(proc) || AllowPatterns.Any(p => Decide.WildcardMatch(p, proc)));

    public static bool Allowed(string proc) => !IsDenied(proc) && (AllowAll || MatchesAllowName(proc));

    /// Allowed by name/wildcard, allow_all, or a path rule whose files and folders are protected right now (cached check).
    public static bool Allowed(string proc, string imagePath) =>
        !IsDenied(proc) && (AllowAll || MatchesAllowName(proc) || PathRuleFor(imagePath, false) != null);

    /// Allowed process by pid (deny always wins; then allow_all, name/wildcard, path rule, and optionally allow_children).
    public static bool AllowedPid(int pid, string proc, string imagePath = null)
    {
        if (IsDenied(proc)) return false;
        if (AllowAll || MatchesAllowName(proc)) return true;
        if (AllowPaths.Count > 0 && PathRuleFor(imagePath ?? ImagePath?.Invoke(pid), false) != null) return true;
        if (AllowChildren && pid > 0)
        {
            if (IsLaunchedPid?.Invoke(pid) == true) return true;
            if (Ancestors?.Invoke(pid) is { Count: > 0 } chain)
                foreach (var (apid, aexe) in chain)
                {
                    if (IsDenied(aexe)) return false;
                    if (IsLaunchedPid?.Invoke(apid) == true || MatchesAllowName(aexe)) return true;
                    if (AllowPaths.Count > 0 && PathRuleFor(ImagePath?.Invoke(apid), false) != null) return true;
                }
        }
        return false;
    }

    /// First path rule matching the file whose protection check passes; launch: only rules with "launch": true,
    /// checked fresh (no cache) right before starting. reason: why no rule applies (for error messages).
    public static Decide.PathRule PathRuleFor(string imagePath, bool launch) => PathRuleFor(imagePath, launch, out _);

    public static Decide.PathRule PathRuleFor(string imagePath, bool launch, out string reason)
    {
        reason = AllowPaths.Count == 0 ? "no allow_paths rules" : "no allow_paths rule matches";
        if (string.IsNullOrEmpty(imagePath) || AllowPaths.Count == 0) return null;
        foreach (var r in AllowPaths)
        {
            if ((launch && !r.Launch) || !Decide.PathMatch(r, imagePath)) continue;
            var v = FileCheck == null ? "no protection check available" : FileCheck(imagePath, r.Stem, launch);
            if (v == null) return r;
            reason = "rule " + r.Pattern + " matches, but " + v;
        }
        return null;
    }

    // ------------------------------------------------------------ reload on change

    static string loadedSig;

    /// Names, sizes and times of config.json and config.d\*.json: changes when a file is added, removed or edited.
    static string Signature()
    {
        var sb = new System.Text.StringBuilder();
        var cj = new FileInfo(Path.Combine(Dir, "config.json"));
        sb.Append(cj.Exists ? cj.Length + "@" + cj.LastWriteTimeUtc.Ticks : "-");
        var dDir = Path.Combine(Dir, "config.d");
        if (Directory.Exists(dDir))
            foreach (var f in Directory.GetFiles(dDir, "*.json").OrderBy(x => x, StringComparer.Ordinal))
            {
                var fi = new FileInfo(f);
                sb.Append('|').Append(fi.Name).Append(':').Append(fi.Length).Append('@').Append(fi.LastWriteTimeUtc.Ticks);
            }
        return sb.ToString();
    }

    static readonly object reloadGate = new();

    /// Reads the files again when they changed since the last load. A broken file keeps the previous configuration
    /// (returned as error text, also logged). instance and upstream_pipe are kept (they name the pipe and task,
    /// a change needs a restart). Returns null when nothing changed or the reload worked.
    static string reloadError;

    public static string ReloadIfChanged()
    {
        lock (reloadGate)
        {
            string sig;
            try { sig = Signature(); } catch (Exception e) { return "config signature: " + e.Message; }
            if (sig == loadedSig) return reloadError;
            try
            {
                Load(true);
                reloadError = null;
                Log.Write("config reloaded: allow=" + string.Join(",", Allow.Concat(AllowPatterns)) +
                          (AllowAll ? " allow_all=true" : "") + (AllowChildren ? " allow_children=true" : "") +
                          (Deny.Count + DenyPatterns.Count > 0 ? " deny=" + string.Join(",", Deny.Concat(DenyPatterns)) : "") +
                          " allow_paths=" + AllowPaths.Count +
                          (AllowPathsIgnored.Count > 0 ? " ignored=[" + string.Join("; ", AllowPathsIgnored.Select(x => x.Rule + " (" + x.Reason + ")")) + "]" : "") +
                          (LaunchIgnored.Count > 0 ? " launch_ignored=[" + string.Join("; ", LaunchIgnored.Select(x => x.Rule + " (" + x.Reason + ")")) + "]" : "") +
                          " launch=" + string.Join(",", Launch.Keys) + " files=" + string.Join(",", Files.Select(f => f.file)));
                return null;
            }
            catch (Exception e)
            {
                // Load publishes nothing on an error: the previous configuration stays, except the path rules, which are
                // suspended (an administrator may have removed one while another file is broken: fail closed)
                AllowPaths = new();
                loadedSig = sig;
                reloadError = "configuration changed but cannot be read (previous configuration kept, allow_paths suspended until fixed): " + e.Message;
                Log.Write("config reload failed: " + e.Message);
                return reloadError;
            }
        }
    }
}

static class Log
{
    static readonly object gate = new();
    static string path;

    public static void Init()
    {
        var d = Path.Combine(Config.Dir, "logs");
        Directory.CreateDirectory(d);
        path = Path.Combine(d, "agent.log");
    }

    public static void Write(string msg)
    {
        if (path == null) return;
        lock (gate)
        {
            try
            {
                var fi = new FileInfo(path);
                if (fi.Exists && fi.Length > 5_000_000) File.Move(path, path + ".1", true);
                File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss.fff") + " " + msg + "\n");
            }
            catch { }
        }
    }

    static readonly HashSet<string> RedactKeys = new(StringComparer.OrdinalIgnoreCase) { "text", "value", "value_contains", "password", "passwort", "kennwort", "secret" };
    // stay readable in an object marked "secret": true (tool and action names, never the secret itself)
    static readonly HashSet<string> SecretKeep = new(StringComparer.OrdinalIgnoreCase) { "action", "tool" };

    static bool MarkedSecret(JsonObject o) =>
        o.TryGetPropertyValue("secret", out var m) && m is JsonValue mv && mv.TryGetValue<bool>(out var b) && b;

    /// Secret values in the arguments: every string directly in an object marked "secret": true (the client's
    /// --secret-stdin puts the value there under any field name, so the field name cannot be relied on).
    public static List<string> SecretValues(JsonNode args)
    {
        var found = new List<string>();
        void walk(JsonNode n)
        {
            if (n is JsonObject o)
            {
                bool mark = MarkedSecret(o);
                foreach (var kv in o)
                {
                    if (mark && !SecretKeep.Contains(kv.Key) && kv.Value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0)
                        found.Add(s);
                    else walk(kv.Value);
                }
            }
            else if (n is JsonArray a) foreach (var x in a) walk(x);
        }
        walk(args);
        return found.Distinct().OrderByDescending(s => s.Length).ToList();
    }

    /// Replaces every occurrence of a secret value in a log text (the value itself is searched, not a field name).
    /// Values under 4 characters are replaced only where they make up the whole text (else every "a" would vanish).
    public static string Scrub(string text, IReadOnlyList<string> secrets)
    {
        if (string.IsNullOrEmpty(text) || secrets == null) return text;
        foreach (var s in secrets)
        {
            if (text == s) return "<secret>";
            if (s.Length >= 4) text = text.Replace(s, "<secret>", StringComparison.Ordinal);
        }
        return text;
    }

    static readonly JsonSerializerOptions RedactJsonOpt = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    /// Arguments for the log: texts, values and secret fields only as their length; in an object marked
    /// "secret": true every string except tool/action; every occurrence of such a secret value anywhere else too.
    public static string Redact(JsonNode args)
    {
        if (args == null) return "{}";
        var secrets = SecretValues(args);
        var c = args.DeepClone();
        void walk(JsonNode n)
        {
            if (n is JsonObject o)
            {
                bool mark = MarkedSecret(o);
                foreach (var k in o.Select(kv => kv.Key).ToList())
                {
                    if (o[k] is JsonValue v && v.TryGetValue<string>(out var s))
                    {
                        if (RedactKeys.Contains(k) || (mark && !SecretKeep.Contains(k))) o[k] = "<" + s.Length + " chars>";
                        else o[k] = Scrub(s, secrets);
                    }
                    else walk(o[k]);
                }
            }
            else if (n is JsonArray a)
                for (int i = 0; i < a.Count; i++)
                    if (a[i] is JsonValue v && v.TryGetValue<string>(out var s)) a[i] = Scrub(s, secrets);
                    else walk(a[i]);
        }
        walk(c);
        return Scrub(c.ToJsonString(RedactJsonOpt), secrets);
    }
}

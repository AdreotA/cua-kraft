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
/// add to passthrough_deny, own sections for extensions (Config.Sections). Core switches
/// (instance, upstream_*, passthrough, desktop_capture, idle_minutes, uia_*) are read only from config.json.
static class Config
{
    /// Program folder (one level above bin), writable only by administrators: config and log live here
    /// so the elevated agent never writes into the user profile (junction/symlink attacks).
    /// Only tests change it (tests/Kraft.Tests compiles Config.cs into its own assembly); not for extensions.
    public static string Dir { get; internal set; } = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    public static HashSet<string> Allow = new(StringComparer.OrdinalIgnoreCase);
    public static Dictionary<string, string[]> Launch = new(StringComparer.OrdinalIgnoreCase);
    public static int IdleMinutes = 15;
    public static uint UiaConnectionMs = 2000, UiaTransactionMs = 3000;
    public static string Instance = "cua-kraft";
    public static string UpstreamPipe = "cua-driver";
    public static int UpstreamTimeoutMs = 180_000;
    public static bool DesktopCapture = true;
    /// Passthrough to cua-driver: on/off and a list of blocked tool names. Passed-through tools are NOT subject to the
    /// kraft allowlist (cua-driver operates on all windows), which is why it can be switched off on the machine.
    public static bool Passthrough = true;
    /// Default deny list (applies when config.json has no passthrough_deny): start/kill processes, read/write the clipboard
    /// (password managers copy passwords there), read/write the driver configuration, installations.
    public static readonly string[] PassDenyDefault =
        { "kill_app", "launch_app", "clipboard_read", "clipboard_write", "get_config", "set_config", "install_extension", "install_ffmpeg" };
    public static HashSet<string> PassDeny = new(PassDenyDefault, StringComparer.OrdinalIgnoreCase);
    public static string TaskName => Instance + "-agent";
    static readonly System.Text.RegularExpressions.Regex NameRe = new("^[a-z0-9][a-z0-9-]{0,39}$");

    /// All files read, in order (config.json first, then config.d\*.json), for Sections and the log.
    public static List<(string file, JsonObject json)> Files = new();
    static readonly string[] CoreOnly = { "instance", "upstream_pipe", "upstream_timeout_ms", "desktop_capture", "passthrough",
                                          "idle_minutes", "uia_connection_ms", "uia_transaction_ms" };

    public static void Load()
    {
        var path = Path.Combine(Dir, "config.json");
        Files = new();
        Allow = new(StringComparer.OrdinalIgnoreCase);
        Launch = new(StringComparer.OrdinalIgnoreCase);
        PassDeny = new(PassDenyDefault, StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(path)) return;   // without a file nothing is allowed
        var j = JsonNode.Parse(File.ReadAllText(path));
        Files.Add(("config.json", j as JsonObject ?? throw new InvalidDataException("config.json: not a JSON object")));
        var dDir = Path.Combine(Dir, "config.d");
        if (Directory.Exists(dDir))
            foreach (var f in Directory.GetFiles(dDir, "*.json").OrderBy(x => Path.GetFileName(x), StringComparer.Ordinal))
            {
                var name = "config.d/" + Path.GetFileName(f);
                if (JsonNode.Parse(File.ReadAllText(f)) is not JsonObject po) throw new InvalidDataException(name + ": not a JSON object");
                foreach (var k in CoreOnly)
                    if (po.ContainsKey(k)) throw new InvalidDataException(name + ": '" + k + "' is only allowed in config.json");
                Files.Add((name, po));
            }
        if (j?["instance"] is JsonNode inst)
        {
            var n = inst.GetValue<string>();
            if (!NameRe.IsMatch(n)) throw new InvalidDataException("config.json: instance '" + n + "' invalid (a-z, 0-9, -)");
            Instance = n;
        }
        if (j?["upstream_pipe"] is JsonNode up)
        {
            var n = up.GetValue<string>();
            if (!NameRe.IsMatch(n)) throw new InvalidDataException("config.json: upstream_pipe '" + n + "' invalid");
            UpstreamPipe = n;
        }
        if (j?["upstream_timeout_ms"] is JsonNode ut) UpstreamTimeoutMs = Math.Clamp(ut.GetValue<int>(), 5000, 600_000);
        if (j?["desktop_capture"] is JsonNode dc) DesktopCapture = dc.GetValue<bool>();
        if (j?["passthrough"] is JsonNode pt) Passthrough = pt.GetValue<bool>();
        PassDeny = new(PassDenyDefault, StringComparer.OrdinalIgnoreCase);
        if (j?["passthrough_deny"] is JsonArray pd)
        {
            PassDeny = new(StringComparer.OrdinalIgnoreCase);   // an explicit list replaces the default list (even [])
            foreach (var d in pd) PassDeny.Add(d.GetValue<string>());
        }
        if (Instance == UpstreamPipe) throw new InvalidDataException("config.json: instance and upstream_pipe must not be equal");
        // profiles add to the deny list (only tighten, never loosen)
        foreach (var (_, po) in Files.Skip(1))
            if (po["passthrough_deny"] is JsonArray pdx) foreach (var d in pdx) PassDeny.Add(d.GetValue<string>());
        Allow = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, fo) in Files)
            foreach (var a in fo["allow"]?.AsArray() ?? new JsonArray()) Allow.Add(a.GetValue<string>());
        if (j?["idle_minutes"] is JsonNode im) IdleMinutes = im.GetValue<int>();
        if (j?["uia_connection_ms"] is JsonNode cm) UiaConnectionMs = cm.GetValue<uint>();
        if (j?["uia_transaction_ms"] is JsonNode tm) UiaTransactionMs = tm.GetValue<uint>();
        Launch = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (fname, fo) in Files)
            if (fo["launch"] is JsonObject lo)
                foreach (var kv in lo)
                {
                    if (Launch.ContainsKey(kv.Key)) throw new InvalidDataException(fname + ": launch '" + kv.Key + "' is already defined");
                    Launch[kv.Key] = kv.Value.AsArray().Select(x => x.GetValue<string>()).ToArray();
                }
    }

    /// Configuration extension point: all values of a section from config.json and the profiles, in load order.
    /// Extensions (agent/ext) read their settings only through this, e.g. Config.Sections("redact").
    public static IEnumerable<(string file, JsonNode value)> Sections(string key) =>
        Files.Where(f => f.json[key] != null).Select(f => (f.file, f.json[key]));

    public static bool Allowed(string proc) => Allow.Contains(proc);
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

    static readonly HashSet<string> RedactKeys = new(StringComparer.OrdinalIgnoreCase) { "text", "value", "password", "passwort", "kennwort", "secret" };

    /// Arguments for the log: texts, values and secret fields only as their length.
    public static string Redact(JsonNode args)
    {
        if (args == null) return "{}";
        var c = JsonNode.Parse(args.ToJsonString());
        void walk(JsonNode n)
        {
            if (n is JsonObject o)
                foreach (var k in o.Select(kv => kv.Key).ToList())
                {
                    if (RedactKeys.Contains(k) && o[k] is JsonValue v && v.TryGetValue<string>(out var s))
                        o[k] = "<" + s.Length + " chars>";
                    else walk(o[k]);
                }
            else if (n is JsonArray a) foreach (var x in a) walk(x);
        }
        walk(c);
        return c.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() });
    }
}

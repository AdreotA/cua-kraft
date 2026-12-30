using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

/// MCP server (JSON-RPC, one line per message) on \\.\pipe\<instance> (default cua-kraft), only for the current user.
/// Unknown tools are forwarded unchanged to cua-driver (upstream), so agents need only one endpoint.
static class Server
{
    public static string PipeName => Config.Instance;
    /// Version from the project file (the SDK appends "+commit", which is cut off).
    public static readonly string Version = (typeof(Server).Assembly
        .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
        .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "0.0.0").Split('+')[0];
    static readonly JsonSerializerOptions JsonOpt = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    static readonly SemaphoreSlim toolGate = new(1, 1);
    static readonly List<Thread> abandoned = new();
    static readonly Dictionary<long, (DateTime Until, Thread Worker)> poisoned = new();
    // pid -> start time: a pid alone may be reused by another process after the started one ended
    // processes started by launch, with their Process object: its open handle keeps Windows from giving the pid to
    // another process until kill (or the next launch, once the process has ended) closes it
    static readonly Dictionary<int, (Process P, DateTime Started)> launched = new();
    static long lastActivity = Environment.TickCount64;
    static int active;

    /// Seconds a window stays locked after a timed-out call (0 = free). The lock protects against piling up calls in a
    /// hanging program; it ends early once the timed-out call has returned and the program answers UIA again (a setup
    /// wizard that was only busy while starting: 60 s of window_cooldown for nothing).
    public static int CooldownLeft(IntPtr h)
    {
        (DateTime Until, Thread Worker) p;
        lock (poisoned)
        {
            if (!poisoned.TryGetValue((long)h, out p)) return 0;
            if (DateTime.UtcNow >= p.Until) { poisoned.Remove((long)h); return 0; }
        }
        if (Decide.EndCooldown(p.Worker?.IsAlive == true, () => Uia.UiaReady(h, 1500)))
        {
            lock (poisoned) poisoned.Remove((long)h);
            Log.Write("cooldown of window " + (long)h + " ended early: UIA answers again");
            return 0;
        }
        return Math.Max(1, (int)Math.Ceiling((p.Until - DateTime.UtcNow).TotalSeconds));
    }

    /// True in the local stdio mode (kraft.exe mcp): the agent runs in the MCP client's own process tree, at the
    /// user's own integrity level, without pipe, task or SSH.
    public static bool Local;
    /// Whether this process runs elevated (high integrity or above): decides what hints say about UIPI.
    public static bool Elevated => Native.OwnIntegrity() >= 0x3000;

    /// Shared start-up of both modes: hooks, configuration, log, UI Automation, extensions. null = ready, else the exit code.
    /// takeMutex: the elevated agent runs once per instance; the local mode may run once per MCP client.
    internal static int? Init(bool takeMutex, out Mutex mutex)
    {
        mutex = null;
        Config.StemCheck = PathGuard.CheckStem;
        Config.FileCheck = PathGuard.Check;
        Config.ImagePath = Native.ProcImage;
        Config.Ancestors = pid => Native.AncestorChain(pid, 4);
        Config.IsLaunchedPid = IsLaunchedPid;
        try { Config.Load(); }
        catch (Exception e)
        {
            Log.Init(); Log.Write("config.json unreadable: " + e.Message + ", exiting");
            if (Local) Console.Error.WriteLine("kraft mcp: configuration unreadable: " + e.Message);
            return 1;
        }
        if (takeMutex)
        {
            mutex = new Mutex(true, "Local\\" + Config.TaskName, out bool created);
            if (!created) return 0;
        }
        Log.Init();
        var initDone = new ManualResetEventSlim();
        Exception initErr = null;
        // create the UIA object once in the MTA (usable from all MTA worker threads)
        var it = new Thread(() => { try { Uia.Init(); } catch (Exception e) { initErr = e; } initDone.Set(); });
        it.SetApartmentState(ApartmentState.MTA);
        it.Start();
        initDone.Wait();
        if (initErr != null) { Log.Write("UIA init failed: " + initErr); if (Local) Console.Error.WriteLine("kraft mcp: UI Automation init failed: " + initErr.Message); return 1; }
        try { Extensions.Load(Tools.CoreNames, Uia.CoreActions); }
        catch (Exception e) { Log.Write("extensions cannot be loaded: " + e.Message + ", exiting"); return 1; }
        var risky = Environment.GetEnvironmentVariables().Keys.Cast<string>()
            .Where(k => new[] { "CORECLR_", "COR_", "COMPLUS_", "DOTNET_" }.Any(p => k.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(k => k).ToList();
        Log.Write($"start pid={Environment.ProcessId} v{Version} mode={(Local ? "local-mcp" : "pipe")} instance={Config.Instance} upstream={Config.UpstreamPipe} passthrough={(Config.Passthrough ? "on" : "off")} desktop_capture={(Config.DesktopCapture ? "on" : "off")} denied={string.Join(",", Config.PassDeny)} elevated={Elevated} integrity=0x{Native.OwnIntegrity():X} allow={string.Join(",", Config.Allow.Concat(Config.AllowPatterns))}{(Config.AllowAll ? " allow_all=true" : "")}{(Config.AllowChildren ? " allow_children=true" : "")}{(Config.Deny.Count + Config.DenyPatterns.Count > 0 ? " deny=" + string.Join(",", Config.Deny.Concat(Config.DenyPatterns)) : "")} allow_paths={Config.AllowPaths.Count}{(Config.AllowPathsIgnored.Count > 0 ? " ignored=[" + string.Join("; ", Config.AllowPathsIgnored.Select(x => x.Rule + " (" + x.Reason + ")")) + "]" : "")} files={string.Join(",", Config.Files.Select(f => f.file))} extensions={Extensions.Summary()} runtime-vars=[{string.Join(",", risky)}]");
        return null;
    }

    /// Local stdio MCP server (kraft.exe mcp): JSON-RPC lines on stdin/stdout, logs only to the log file and stderr.
    /// Runs as the calling user at its integrity level; needs no administrator rights, sshd, scheduled task or key.
    public static int RunLocal()
    {
        Local = true;
        if (Init(takeMutex: false, out _) is int rc) return rc;
        var allowed = Config.AllowAll ? "all processes" : string.Join(",", Config.Allow.Concat(Config.AllowPatterns));
        Console.Error.WriteLine("cua-kraft " + Version + " local MCP server (" + (Elevated ? "elevated" : "unprivileged") + "), config " +
            Path.Combine(Config.Dir, "config.json") + ", allow: " + (allowed != "" ? allowed : "nothing yet (pass --allow app.exe)"));
        // programs started by launch must not inherit the MCP client's stdio pipes: they would keep them open after
        // this server ends, and a client waiting for end-of-file would hang
        Native.StdHandlesNotInheritable();
        using var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        Pump(stdin, stdout, null);
        // stdin ended (the client closed the connection): exit even if helper threads (event hooks) are still alive
        Log.Write("stdin closed, exiting");
        Environment.Exit(0);
        return 0;
    }

    public static int Run()
    {
        if (Init(takeMutex: true, out var mutex) is int rc) return rc;
        GC.KeepAlive(mutex);

        new Thread(() =>
        {
            long prev = Environment.TickCount64;
            while (true)
            {
                Thread.Sleep(5000);
                long now = Environment.TickCount64;
                // stall detection: process/VM did not run for a while (e.g. VM without CPU time)
                if (now - prev > 13000) Log.Write("gap: " + (now - prev - 5000) + " ms without execution (VM/process paused?)");
                prev = now;
                if (Volatile.Read(ref active) == 0 && Environment.TickCount64 - Interlocked.Read(ref lastActivity) > Config.IdleMinutes * 60_000L)
                {
                    Log.Write("idle " + Config.IdleMinutes + " min, exiting");
                    Environment.Exit(0);
                }
            }
        }) { IsBackground = true }.Start();

        NamedPipeServerStream Create(bool first) => new NamedPipeServerStream(PipeDirection.InOut, true, false,
            Native.CreateSecurePipe(PipeName, WindowsIdentity.GetCurrent().User.Value, first));
        NamedPipeServerStream srv;
        try { srv = Create(true); }
        catch (Exception e)
        {
            Log.Write("Pipe " + PipeName + " cannot be created (in use or no permission): " + e.Message + ", exiting");
            return 5;
        }
        while (true)
        {
            srv.WaitForConnection();
            // create the next instance BEFORE serving the client: the name is never free (otherwise someone
            // else could re-create it with their own security descriptor)
            NamedPipeServerStream next = null;
            while (next == null)
            {
                try { next = Create(false); }
                catch (Exception e) { Log.Write("pipe instance: " + e.Message); Thread.Sleep(500); }
            }
            var cur = srv;
            new Thread(() => Client(cur)) { IsBackground = true }.Start();
            srv = next;
        }
    }

    static void Client(NamedPipeServerStream s)
    {
        var r = new StreamReader(s, new UTF8Encoding(false));
        var w = new StreamWriter(s, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        Pump(r, w, s);
    }

    /// One MCP connection: a request per line in, a response per line out, until the reader ends.
    static void Pump(TextReader r, TextWriter w, IDisposable owner)
    {
        Interlocked.Increment(ref active);
        Upstream up = null;
        try
        {
            string line;
            while ((line = r.ReadLine()) != null)
            {
                Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                JsonNode req;
                try { req = JsonNode.Parse(line); } catch { continue; }
                up ??= new Upstream();
                var resp = Handle(req, up);
                if (resp != null) w.WriteLine(resp.ToJsonString(JsonOpt));
                Interlocked.Exchange(ref lastActivity, Environment.TickCount64);
                if (exitAfterReply)
                {
                    Log.Write("too many hung worker threads, exiting (restart on next call)");
                    if (Local) Console.Error.WriteLine("kraft mcp: three calls hung in unresponsive programs, exiting; the MCP client restarts the server");
                    Environment.Exit(3);
                }
            }
        }
        catch (IOException) { }
        catch (Exception e) { Log.Write("client error: " + e.Message); }
        finally { Interlocked.Decrement(ref active); up?.Dispose(); try { owner?.Dispose(); } catch { } }
    }

    static volatile bool exitAfterReply;

    internal static JsonObject Handle(JsonNode req, Upstream up)
    {
        var id = req["id"]?.DeepClone();
        var method = (string)req["method"];
        if (id == null) return null;   // Notification
        JsonNode result;
        try
        {
            switch (method)
            {
                case "initialize":
                    result = new JsonObject
                    {
                        ["protocolVersion"] = (string)req["params"]?["protocolVersion"] ?? "2025-06-18",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                        ["serverInfo"] = new JsonObject { ["name"] = "cua-kraft", ["version"] = Version },
                        ["instructions"] = Tools.Instructions + Tools.PassInstructions,
                    };
                    break;
                case "ping": result = new JsonObject(); break;
                case "tools/list":
                {
                    var o = new JsonObject { ["tools"] = Tools.ListWithUpstream(up) };
                    foreach (var kv in up.ListMeta) o[kv.Key] = kv.Value?.DeepClone();
                    result = o;
                    break;
                }
                case "tools/call":
                {
                    // profiles changed on disk count from this call on (no agent restart)
                    var cfgWarn = Config.ReloadIfChanged();
                    var p = req["params"] as JsonObject;
                    var name = (string)p?["name"];
                    if (p?["arguments"] is JsonNode an && an is not JsonObject)
                        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32602, ["message"] = "Invalid params: arguments must be an object" } };
                    if (name != null && !Tools.Own(name))
                    {
                        if (!Config.Passthrough || Config.PassDeny.Contains(name))
                        {
                            Log.Write($"pass {name} -> not_allowed (config.json passthrough)");
                            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject
                            {
                                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["code"] = "not_allowed",
                                    ["error"] = "Tool " + name + " is blocked in cua-kraft: " + (Config.Passthrough ? "listed in passthrough_deny" : "passthrough is off") +
                                    (Local ? " (config.json in " + Config.Dir + ")" : " (config.json in the program folder, changeable only elevated)") + ". Blocked by default: " + string.Join(", ", Config.PassDenyDefault) }.ToJsonString(JsonOpt) }),
                                ["isError"] = true,
                            } };
                        }
                        return Pass(id, p, up);
                    }
                    result = Call(p);
                    if (cfgWarn != null && result is JsonObject ro && ro["content"] is JsonArray rc)
                        rc.Add(new JsonObject { ["type"] = "text", ["text"] = "cua-kraft: " + cfgWarn });
                    break;
                }
                default:
                    return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "unknown: " + method } };
            }
        }
        catch (Exception e)
        {
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject { ["code"] = -32603, ["message"] = e.Message } };
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    static JsonObject Call(JsonObject p)
    {
        var name = (string)p?["name"];
        var args = p?["arguments"] as JsonObject ?? new JsonObject();
        var sw = Stopwatch.StartNew();
        JsonObject res = null;
        string err = null, code = null;
        JsonObject extra = null;
        int budget = 0;
        try { budget = Tools.Budget(name, args); }
        catch (ToolError te) { code = te.Code; err = te.Message; }   // timeout_ms and the like of the wrong type
        bool locked = false;
        var secrets = Log.SecretValues(args);   // exception texts may quote an argument: scrub every log line of this call
        var holder = new long[1];
        if (code != null) { }
        else if (!toolGate.Wait(Math.Min(budget, 2000)))
        { code = "busy"; err = "another call is still running"; }
        else
        {
            try
            {
                Exception ex = null;
                var th = new Thread(() =>
                {
                    Wins.Holder = holder;
                    try { res = Recorder.Wrap(name, args, () => Tools.Run(name, args)); }
                    catch (Exception e) { ex = e; }
                    locked = Native.SessionLocked();
                }) { IsBackground = true };
                th.SetApartmentState(ApartmentState.MTA);
                th.Start();
                if (!th.Join(budget + 2000))
                {
                    code = "timeout";
                    err = "time limit of " + (budget + 2000) + " ms exceeded; window blocked for up to 60 s (until the program answers again)";
                    // no window enumeration in the client thread (could block itself): value comes from the worker thread
                    if (Volatile.Read(ref holder[0]) != 0) lock (poisoned) poisoned[holder[0]] = (DateTime.UtcNow.AddSeconds(60), th);
                    lock (abandoned)
                    {
                        abandoned.Add(th);
                        abandoned.RemoveAll(t => !t.IsAlive);
                        if (abandoned.Count >= 3) exitAfterReply = true;
                    }
                }
                else if (ex is ToolError te) { code = te.Code; err = te.Message; extra = te.Extra; }
                else if (ex is System.Runtime.InteropServices.COMException ce)
                {
                    // UIA errors with their meaning (element_gone, uia_timeout) instead of a bare "error"
                    var te2 = Uia.FromCom(ce, name); code = te2.Code; err = te2.Message; Log.Write(Log.Scrub("exception in " + name + ": " + ex, secrets));
                }
                else if (ex != null) { code = "error"; err = ex.GetType().Name + ": " + ex.Message; Log.Write(Log.Scrub("exception in " + name + ": " + ex, secrets)); }
            }
            // Deliberate trade-off: after a timeout the gate is released although the abandoned worker may still run.
            // Holding it would block every later call behind one hung program; instead its window is poisoned for 60 s
            // and the agent exits after three abandoned workers (above).
            finally { toolGate.Release(); }
        }
        JsonObject img = null;
        if (res?["_image"] is JsonObject im) { res.Remove("_image"); img = im; }
        else if (extra?["_image"] is JsonObject em) { extra.Remove("_image"); img = em; }
        var outObj = res ?? new JsonObject { ["code"] = code, ["error"] = err };
        if (res == null && extra != null) foreach (var kv in extra.ToList()) { extra.Remove(kv.Key); outObj[kv.Key] = kv.Value; }
        if (locked) outObj["screen_locked"] = true;   // the call worked behind the lock screen: callers may have to stop there
        Log.Write(Log.Scrub($"{name} {Log.Redact(args)} -> {(res != null ? "ok " + ((string)res["effect"] ?? (img != null ? (string)res["method"] + " " + res["width"] + "x" + res["height"] + " " + res["bytes"] + "B" : "")) : code)} {sw.ElapsedMilliseconds}ms", secrets));
        var content = new JsonArray();
        if (img != null) content.Add(new JsonObject { ["type"] = "image", ["mimeType"] = img["mimeType"]?.DeepClone(), ["data"] = img["data"]?.DeepClone() });
        content.Add(new JsonObject { ["type"] = "text", ["text"] = outObj.ToJsonString(JsonOpt) });
        return new JsonObject { ["content"] = content, ["isError"] = res == null };
    }

    /// Unknown tool to cua-driver, response like the "cua-driver mcp" proxy: tool errors as result.isError,
    /// transport errors as JSON-RPC error -32603.
    static JsonObject Pass(JsonNode id, JsonObject p, Upstream up)
    {
        var sw = Stopwatch.StartNew();
        var name = (string)p["name"];
        var args = p["arguments"] as JsonObject;
        string note = null;
        JsonObject result;
        try
        {
            var sent = up.DesktopPixelFix(name, args, out note);
            if (RdpNote(name, args) is string rn) note = note == null ? rn : note + "; " + rn;
            if (GeckoChord(name, args))
            {
                Log.Write($"pass {name} {Log.Redact(args)} -> background_unavailable");
                return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = new JsonObject { ["code"] = "background_unavailable",
                        ["error"] = "Key combination not sent: a Firefox-based window ignores posted modifier keys and types the plain letter into the " +
                                    "field (ctrl+a became \"a\"). Use delivery_mode foreground, or act set_value, which replaces the whole value in the background" }.ToJsonString(JsonOpt) }),
                    ["isError"] = true,
                } };
            }
            result = up.Call(name, sent);
        }
        catch (UpstreamError e)
        {
            Log.Write($"pass {name} {Log.Redact(args)} -> upstream {e.Code} {sw.ElapsedMilliseconds}ms");
            return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = new JsonObject
            { ["code"] = -32603, ["message"] = "daemon transport error forwarding `" + name + "`: " + e.Message + " (cua-kraft: " + e.Code + ")" } };
        }
        if (note != null)
        {
            // as a separate text part so the caller sees it too (MCP clients ignore unknown fields)
            result["_kraft"] = new JsonObject { ["hint"] = note };
            if (result["content"] is JsonArray ca) ca.Add(new JsonObject { ["type"] = "text", ["text"] = "cua-kraft: " + note });
        }
        bool isErr = (bool?)result["isError"] == true;
        try { Recorder.Pass(name, args, isErr, sw.ElapsedMilliseconds); } catch (Exception e) { Log.Write("record pass: " + e.Message); }
        Log.Write($"pass {name} {Log.Redact(args)} -> {(isErr ? "isError" : "ok")}{(note != null ? " px" : "")} {sw.ElapsedMilliseconds}ms");
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result };
    }

    // ------------------------------------------------------------ launch / kill (own processes only)

    public static JsonObject Launch(JsonObject a)
    {
        var afterRead = Decide.ParseAfterRead(a.Str("after_read"));
        if (afterRead == "invalid") throw new ToolError("bad_args", "after_read: auto | diff | tree | compact | visual | auto_visual");
        bool afterCompact = a.Bool("compact", false);
        bool reuseExisting = a.Bool("reuse_existing", false);
        var waitTitle = a.Str("wait_title");
        string[] cmd;
        string key;
        if (a.Str("path") is string lp)
        {
            // a program by path: only files matching an allow_paths rule with "launch": true, protection checked now
            if (a.Str("name") != null) throw new ToolError("bad_args", "give either name or path");
            if (!Path.IsPathFullyQualified(lp) || lp.StartsWith(@"\\")) throw new ToolError("bad_args", "path must be a full local path (X:\\...\\file.exe)");
            key = Path.GetFullPath(lp);
            if (!File.Exists(key)) throw new ToolError("not_found", "file does not exist: " + key);
            key = PathGuard.LongPath(key) ?? throw new ToolError("not_found", "path cannot be resolved: " + key);   // 8.3 names
            // exactly the program of a named launch entry without arguments: allowed like the name
            var named = Decide.LaunchNameFor(Config.Launch, key);
            if (named == null && Config.PathRuleFor(key, true, out var why) == null)
                throw new ToolError("not_allowed", "path not startable: " + why + "; or start a configured program by name (allowed)", new JsonObject
                {
                    ["allowed"] = new JsonArray(Config.Launch.Keys.Select(k => (JsonNode)k).ToArray()),
                    ["launch_rules"] = new JsonArray(Config.AllowPaths.Where(r => r.Launch).Select(r => (JsonNode)r.Pattern).ToArray()),
                    ["ignored_rules"] = IgnoredRules(),
                });
            cmd = new[] { key };
        }
        else
        {
            key = a.Str("name") ?? throw new ToolError("bad_args", "name or path missing");
            if (!Config.Launch.TryGetValue(key, out cmd))
            {
                string why = null;
                cmd = Local ? Decide.SystemLaunch(key, SystemFile, Config.Allowed, out why) : null;
                if (cmd == null)
                    throw new ToolError("not_allowed", "launch target '" + key + "' not in config.json launch" + (Local
                        ? "; programs of the Windows folder start by file name when their process is allowed (notepad.exe, " +
                          "certmgr.msc with mmc.exe allowed): " + why
                        : ""), new JsonObject
                    { ["allowed"] = new JsonArray(Config.Launch.Keys.Select(k => (JsonNode)k).ToArray()) });
            }
        }
        var dl = new Deadline(Math.Min(a.Int("timeout_ms", 30000), 60000));
        var beforeWins = Wins.All();
        var before = beforeWins.Select(x => x.H).ToHashSet();
        // Working folder: the program's own folder (older programs write next to their EXE: an MFC program said
        // "no write access to path %s" when started in System32, 26.11.2026); never kraft's folder (the program would
        // block updating bin), otherwise System32.
        var exeDir = Path.IsPathRooted(cmd[0]) ? Path.GetDirectoryName(cmd[0]) : null;
        var wd = Decide.LaunchDir(exeDir, exeDir != null && Directory.Exists(exeDir),
            Path.GetDirectoryName(AppContext.BaseDirectory.TrimEnd('\\', '/')), Environment.SystemDirectory);
        var targetExe = Path.GetFileName(cmd[0]);
        var targetImage = Path.IsPathRooted(cmd[0]) ? (PathGuard.LongPath(cmd[0]) ?? cmd[0]) : null;
        if (reuseExisting)
        {
            var existing = LaunchFindExisting(beforeWins, targetImage, targetExe, waitTitle);
            if (existing.Count == 1)
                return LaunchFinalize(existing[0], existing[0].Pid, wd, waitTitle, afterRead, afterCompact, dl,
                    handedOff: false, reused: true,
                    extraHint: "reused existing window (not started by this call; kill only terminates processes started by launch)");
            if (existing.Count > 1)
                return new JsonObject
                {
                    ["pid"] = null, ["window"] = null, ["reused"] = false,
                    ["existing_windows"] = new JsonArray(existing.Select(x => (JsonNode)x.ToJson()).ToArray()),
                    ["working_dir"] = wd,
                    ["hint"] = "multiple matching windows already exist; pass wait_title to narrow down or target one of existing_windows by hwnd",
                    ["ms"] = dl.Ms,
                };
        }
        var psi = new ProcessStartInfo(cmd[0]) { UseShellExecute = false, WorkingDirectory = wd };
        foreach (var x in cmd.Skip(1)) psi.ArgumentList.Add(x);
        bool asInvoker = false;
        Process p;
        try { p = Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 740 /* ERROR_ELEVATION_REQUIRED */)
        {
            // the program's manifest asks for elevation (mmc.exe: highestAvailable). An unprivileged agent cannot elevate
            // without a UAC prompt; most such programs (certmgr.msc, eventvwr.msc) work unelevated, so start it as invoker
            if (Elevated) throw;
            psi.Environment["__COMPAT_LAYER"] = "RunAsInvoker";
            try { p = Process.Start(psi); asInvoker = true; }
            catch (System.ComponentModel.Win32Exception e2) when (e2.NativeErrorCode == 740)
            {
                throw new ToolError("elevation_required", "launch target '" + key + "' requires elevation and cua-kraft runs unprivileged",
                    new JsonObject { ["hint"] = DecideWins.ForeignHint(false) });
            }
        }
        if (p == null) throw new ToolError("error", "launch target '" + key + "' did not start");
        DateTime started;
        try { started = p.StartTime; } catch (Exception) { started = DateTime.MinValue; }
        lock (launched)
        {
            // ended processes from earlier launches: release their handles (their pids may then be reused)
            foreach (var old in launched.Where(kv => Exited(kv.Value.P)).Select(kv => kv.Key).ToList())
            { launched[old].P.Dispose(); launched.Remove(old); }
            launched[p.Id] = (p, started);
        }
        long? exitedAtMs = null;
        while (!dl.Over)
        {
            WinEvents.Sleep(Decide.WaitPollMs(dl.Ms));   // wakes as soon as a top-level window is created or shown
            Wins.PollDiff(beforeWins, before, out var opened, out _);
            var fresh = opened.Where(x => !x.IsMenu).ToList();
            bool exited;
            try { exited = p.HasExited; } catch (InvalidOperationException) { exited = true; }
            if (exited && exitedAtMs == null) exitedAtMs = dl.Ms;
            int i = Decide.LaunchPick(fresh.Select(x => new Decide.LaunchCand(x.Pid, x.Owner != IntPtr.Zero, x.Title != "",
                x.Allowed)).ToList(), p.Id, exited, dl.Ms);
            if (i < 0)
            {
                if (Decide.LaunchExitGraceElapsed(exited, exitedAtMs, dl.Ms))
                {
                    var existing = LaunchFindExisting(Wins.All(), targetImage, targetExe, reuseExisting ? waitTitle : null);
                    if (existing.Count > 0)
                    {
                        if (reuseExisting && existing.Count == 1)
                            return LaunchFinalize(existing[0], p.Id, wd, waitTitle, afterRead, afterCompact, dl,
                                handedOff: true, reused: true,
                                extraHint: "the started process exited without a new window; reused the existing window (kill only terminates processes started by launch)");
                        var er = new JsonObject { ["pid"] = p.Id, ["window"] = null, ["exited"] = true, ["working_dir"] = wd, ["ms"] = dl.Ms };
                        if (reuseExisting) er["reused"] = false;
                        if (existing.Count == 1) er["existing_window"] = existing[0].ToJson();
                        else er["existing_windows"] = new JsonArray(existing.Select(x => (JsonNode)x.ToJson()).ToArray());
                        er["hint"] = existing.Count == 1
                            ? "the started process exited without a new window, and an existing window of the same program is already open (single-instance app?): pass reuse_existing: true to reuse it or target existing_window"
                            : "the started process exited without a new window, and multiple windows of the same program are already open: target one of existing_windows by hwnd";
                        return er;
                    }
                }
                continue;
            }
            var w = fresh[i];
            var fin = LaunchFinalize(w, p.Id, wd, waitTitle, afterRead, afterCompact, dl, handedOff: w.Pid != p.Id, reused: false);
            if (asInvoker) fin["run_as_invoker"] = true;   // started unelevated although its manifest asks for elevation
            return fin;
        }
        bool gone;
        try { gone = p.HasExited; } catch (InvalidOperationException) { gone = true; }
        return new JsonObject { ["pid"] = p.Id, ["window"] = null, ["working_dir"] = wd, ["hint"] = gone
            ? "the started process has exited without a window of its own, and no single new window of an allowed process appeared: check windows (its process may be missing from allow)"
            : "process is running, but no new window seen", ["ms"] = dl.Ms };
    }

    /// File of the Windows system folders (System32, then the Windows folder), or null.
    static string SystemFile(string name)
    {
        foreach (var d in new[] { Environment.SystemDirectory, Environment.GetFolderPath(Environment.SpecialFolder.Windows) })
        {
            var f = Path.Combine(d, name);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    static List<Win> LaunchFindExisting(List<Win> wins, string targetImage, string targetExe, string waitTitle)
    {
        var cands = wins.Select(w => new Decide.LaunchExistingCand(w.Allowed, w.IsMenu, w.CannotOperate,
            w.Owner != IntPtr.Zero, w.Title != "", w.Proc, w.Image)).ToList();
        var hits = Decide.LaunchExistingMatches(cands, targetImage, targetExe).Select(i => wins[i]).ToList();
        if (!string.IsNullOrEmpty(waitTitle))
            hits = hits.Where(w => w.Title.Contains(waitTitle, StringComparison.OrdinalIgnoreCase)).ToList();
        return hits;
    }

    static JsonObject LaunchFinalize(Win w, int pid, string wd, string waitTitle, string afterRead, bool afterCompact,
        Deadline dl, bool handedOff, bool reused, string extraHint = null)
    {
        // optional: wait until the window title contains a text (a browser shows "Untitled" until the page has loaded)
        if (!string.IsNullOrEmpty(waitTitle))
        {
            while (!Native.Text(w.H).Contains(waitTitle, StringComparison.OrdinalIgnoreCase) && !dl.Over && Native.IsWindow(w.H))
                Thread.Sleep(Decide.WaitPollMs(dl.Ms));
            var now = Wins.TryFromHwnd(w.H) ?? w;
            var tr = new JsonObject { ["pid"] = pid, ["window"] = now.ToJson(), ["working_dir"] = wd, ["ms"] = dl.Ms };
            if (!now.Title.Contains(waitTitle, StringComparison.OrdinalIgnoreCase))
            {
                tr["title_reached"] = false;
                tr["hint"] = "the window title does not contain \"" + waitTitle + "\" yet (page not loaded?" + (now.Hung ? ", window not responding" : "") + "): take a screenshot or read again";
            }
            if (handedOff) tr["handed_off"] = true;
            if (reused) tr["reused"] = true;
            if (extraHint != null && tr["hint"] == null) tr["hint"] = extraHint;
            if (afterRead != null) Uia.AttachAfterRead(tr, now, afterRead, afterCompact, isNewWindow: !reused);
            return tr;
        }
        // the window exists before the program has built its UI: wait (at most 10 s) until UIA answers, so that the
        // first read does not run into the time limit
        bool ready = Uia.UiaReady(w.H, (int)Math.Clamp(dl.Left, 500, 10000));
        var r = new JsonObject { ["pid"] = pid, ["window"] = w.ToJson(), ["working_dir"] = wd, ["ms"] = dl.Ms };
        if (!ready) { r["uia_ready"] = false; r["hint"] = "the program does not answer UI Automation yet (still starting?): wait before read/act"; }
        // the window belongs to another process (the started one handed it over): kill only knows the started pid
        if (handedOff) r["handed_off"] = true;
        if (reused) r["reused"] = true;
        if (extraHint != null && r["hint"] == null) r["hint"] = extraHint;
        if (afterRead != null && ready) Uia.AttachAfterRead(r, w, afterRead, afterCompact, isNewWindow: !reused);
        return r;
    }

    /// Input tools passed through to a Remote Desktop client window (mstsc.exe): posted messages never reach the remote
    /// session and Unicode text (type_text) does not arrive there; only SendInput with the window in front, as key
    /// presses. Said once per call so the caller does not take "effect not verified" for success.
    static readonly HashSet<string> InputTools = new(StringComparer.OrdinalIgnoreCase) { "click", "double_click", "right_click", "type_text", "press_key", "hotkey", "scroll", "drag" };

    static string RdpNote(string name, JsonObject args)
    {
        if (!InputTools.Contains(name) || args?["pid"] is not JsonValue pv || !pv.TryGetValue<int>(out var pid)) return null;
        string proc;
        try { proc = Native.ProcName(pid); } catch { return null; }
        if (!string.Equals(proc, "mstsc.exe", StringComparison.OrdinalIgnoreCase)) return null;
        return "Remote Desktop window (mstsc.exe): posted mouse/key messages do not reach the remote session and type_text " +
               "(Unicode) does not arrive; use delivery_mode foreground (SendInput) with press_key/hotkey, check the effect with a " +
               "screenshot. Input queues up while the session copies over redirected drives (\\\\tsclient). Foreground input takes " +
               "the user's focus: do not use it while someone works on that machine";
    }

    /// hotkey with a modifier, not in the foreground, to a Firefox-based window (see the error text in Pass).
    static bool GeckoChord(string name, JsonObject args)
    {
        if (!string.Equals(name, "hotkey", StringComparison.OrdinalIgnoreCase)) return false;
        var keys = (args?["keys"] as JsonArray)?.Select(k => k is JsonValue v && v.TryGetValue<string>(out var s) ? s : "").ToList();
        if (!Decide.PostedChord(keys, args?.Str("delivery_mode"))) return false;
        try
        {
            if (args["window_id"] is JsonValue wv && wv.TryGetValue<long>(out var h)) return Native.Class((IntPtr)h) == Decide.GeckoClass;
            if (args["pid"] is JsonValue pv && pv.TryGetValue<int>(out var pid)) return Wins.All().Any(w => w.Pid == pid && w.Cls == Decide.GeckoClass);
        }
        catch (Exception e) { Log.Write("gecko check: " + e.Message); }
        return false;
    }

    /// Refused allow_paths rules with their reason (for error messages and windows).
    public static JsonArray IgnoredRules() => new(Config.AllowPathsIgnored
        .Select(x => (JsonNode)new JsonObject { ["rule"] = x.Rule, ["reason"] = x.Reason }).ToArray());

    /// launch entries skipped because their name was already defined.
    public static JsonArray LaunchIgnored() => new(Config.LaunchIgnored
        .Select(x => (JsonNode)new JsonObject { ["rule"] = x.Rule, ["reason"] = x.Reason }).ToArray());

    static bool Exited(Process p)
    {
        try { return p.HasExited; } catch (InvalidOperationException) { return true; }
    }

    /// Whether pid is a currently running process started by kraft's launch tool (for allow_children).
    public static bool IsLaunchedPid(int pid)
    {
        lock (launched)
            return launched.TryGetValue(pid, out var e) && !Exited(e.P);
    }

    public static JsonObject Kill(JsonObject a)
    {
        int pid = a.Int("pid", 0);
        (Process P, DateTime Started) e;
        lock (launched)
        {
            if (!launched.TryGetValue(pid, out e)) throw new ToolError("not_allowed", "only processes started by cua-kraft (launch) may be killed");
            launched.Remove(pid);
        }
        using var p = e.P;
        DateTime now;
        try { now = p.StartTime; } catch (Exception) { now = DateTime.MinValue; }
        // kill through the handle kept since launch: it always refers to the started process, never to a reused pid
        switch (Decide.Kill(handleHeld: true, Exited(p), e.Started, now))
        {
            case Decide.KillVerdict.Exited:
                return new JsonObject { ["pid"] = pid, ["killed"] = false, ["reason"] = "the started process has already exited" };
            case Decide.KillVerdict.Refuse:
                return new JsonObject { ["pid"] = pid, ["killed"] = false, ["reason"] = "the started process cannot be identified safely" };
        }
        try { p.Kill(); p.WaitForExit(5000); }
        catch (InvalidOperationException)
        {
            return new JsonObject { ["pid"] = pid, ["killed"] = false, ["reason"] = "the started process has already exited" };
        }
        return new JsonObject { ["pid"] = pid, ["killed"] = true };
    }
}

/// stdio <-> pipe (invoked via SSH). Starts the agent via the scheduled task if the pipe is missing.
static class Bridge
{
    public static int Run()
    {
        try { Config.Load(); }
        catch (Exception e) { Console.Error.WriteLine("kraft bridge: config.json unreadable: " + e.Message); return 2; }
        NamedPipeClientStream c = null;
        var dl = new Deadline(20000);
        bool started = false;
        while (true)
        {
            c = new NamedPipeClientStream(".", Server.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { c.Connect(started ? 1000 : 300); break; }
            catch (TimeoutException) { c.Dispose(); }
            catch (IOException) { c.Dispose(); }
            if (dl.Over) { Console.Error.WriteLine("kraft bridge: agent not reachable (task " + Config.TaskName + "?)"); return 4; }
            if (!started)
            {
                started = true;
                // the task runs the agent on this account's desktop: without a logged-on desktop session it never starts
                var sess = Native.UserSessions(Environment.UserDomainName, Environment.UserName);
                if (sess != null && sess.Count == 0)
                {
                    Console.Error.WriteLine("kraft bridge: no_interactive_session: " + Environment.UserDomainName + "\\" + Environment.UserName +
                        " has no desktop session on this machine (after a reboot nobody is logged on). Log on at the console or via RDP " +
                        "(a disconnected session is enough), then call again");
                    return 4;
                }
                try
                {
                    var p = Process.Start(new ProcessStartInfo("schtasks.exe", "/run /tn " + Config.TaskName)
                    { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true });
                    p.WaitForExit(10000);
                }
                catch (Exception e) { Console.Error.WriteLine("kraft bridge: schtasks: " + e.Message); }
            }
            Thread.Sleep(200);
        }
        var bad = Native.CheckPipeServer(c.SafePipeHandle.DangerousGetHandle());
        if (bad != null) { Console.Error.WriteLine("kraft bridge: " + bad + " - aborting"); c.Dispose(); return 6; }
        var stdin = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        var stdout = Console.OpenStandardOutput();
        var pr = new StreamReader(c, new UTF8Encoding(false));
        var pw = new StreamWriter(c, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        int pending = 0;
        var done = new ManualResetEventSlim();
        var outT = new Thread(() =>
        {
            try
            {
                string l;
                while ((l = pr.ReadLine()) != null)
                {
                    var b = Encoding.UTF8.GetBytes(l + "\n");
                    stdout.Write(b, 0, b.Length);
                    stdout.Flush();
                    int n = Decide.JsonRpcCount(l, response: true); if (n > 0) Interlocked.Add(ref pending, -n);
                }
            }
            catch { }
            done.Set();
        }) { IsBackground = true };
        outT.Start();
        string line;
        while ((line = stdin.ReadLine()) != null)
        {
            if (line.Trim() == "") continue;
            int n = Decide.JsonRpcCount(line, response: false); if (n > 0) Interlocked.Add(ref pending, n);
            try { pw.WriteLine(line); } catch { break; }
        }
        // stdin closed: wait for pending responses (at most 10 min), then exit
        var wait = new Deadline(600_000);
        while (Volatile.Read(ref pending) > 0 && !done.IsSet && !wait.Over) Thread.Sleep(20);
        c.Dispose();
        return 0;
    }
}

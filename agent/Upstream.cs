using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

class UpstreamError : Exception
{
    public string Code;
    public UpstreamError(string code, string msg) : base(msg) { Code = code; }
}

/// Client for the cua-driver daemon (\\.\pipe\cua-driver, "cua-driver serve" in the same session), talking to it the way
/// "cua-driver mcp --socket" (proxy.rs, 0.34.0) does. The daemon does not speak MCP but lines
///   {"method":"call","name":..,"args":{..},"session_id":".."}  ->  {"ok":true,"result":<CallToolResult>} | {"ok":false,"error":"..","exit_code":n}
/// Flow as in the proxy: one persistent control connection with session_begin (when it ends, the daemon cleans up the session),
/// a separate connection per call with exactly one line each way, the tool list via "list".
/// One instance per kraft client, created on the first passed-through call: as before, every caller has its own
/// cua session. kraft does not start any program from the user profile for this; before every connection it checks that
/// the expected cua-driver.exe (same file as upstream_path), elevated, of the agent's account, validly signed, is answering
/// there (Native.CheckUpstreamServer).
sealed class Upstream : IDisposable
{
    static readonly JsonSerializerOptions JsonOpt = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() };
    static long seq;

    /// Desktop pointer tools (0.34.0 Windows: click/scroll/move_cursor with x,y and drag with from_/to_ at scope "desktop"):
    /// without capture_id they go into a separate driver session, so cua-driver never upscales them after an earlier downscaled
    /// get_desktop_state of the same session (issue 2; the factor is tied to the session key, not to the call).
    static readonly HashSet<string> PxTools = new() { "click", "double_click", "right_click", "drag", "scroll", "move_cursor" };

    readonly string sid = "kraft-" + Environment.ProcessId + "-" + DateTime.UtcNow.Ticks + "-" + Interlocked.Increment(ref seq);
    string PxLabel => "kraftpx-" + sid[6..];
    NamedPipeClientStream control;
    Task<string> controlRead;
    JsonArray tools;
    /// capability_version / schema_version from the daemon "list" (the proxy includes them in tools/list)
    public JsonObject ListMeta = new();
    bool pxStarted;
    public string LastError;

    bool Alive => control != null && controlRead != null && !controlRead.IsCompleted;

    NamedPipeClientStream Open()
    {
        var dl = new Deadline(3000);
        while (true)
        {
            var p = new NamedPipeClientStream(".", Config.UpstreamPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            try { p.Connect(Math.Max(50, 3000 - (int)dl.Ms)); }
            catch (Exception e)
            {
                p.Dispose();
                // The daemon keeps only one waiting instance: retry briefly like the official client (3 s, 50 ms)
                if (!dl.Over && e is IOException) { Thread.Sleep(50); continue; }
                throw new UpstreamError("unavailable", "Pipe \\\\.\\pipe\\" + Config.UpstreamPipe + " unreachable (" + e.GetType().Name + ")");
            }
            var bad = Native.CheckUpstreamServer(p.SafePipeHandle.DangerousGetHandle());
            if (bad != null) { p.Dispose(); throw new UpstreamError("untrusted", bad); }
            return p;
        }
    }

    /// Send one line, read one response line, close the connection.
    JsonObject OneShot(JsonObject req, int timeoutMs)
    {
        using var p = Open();
        var w = new StreamWriter(p, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var r = new StreamReader(p, new UTF8Encoding(false), false, 65536, leaveOpen: true);
        try { w.WriteLine(req.ToJsonString(JsonOpt)); }
        catch (Exception e) { throw new UpstreamError("lost", "Writing to cua-driver failed (" + e.GetType().Name + "), not executed"); }
        using var cts = new CancellationTokenSource(timeoutMs);
        string line;
        try { line = r.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { throw new UpstreamError("timeout", "no response within " + timeoutMs + " ms (result unknown)"); }
        catch (Exception e) { throw new UpstreamError("lost", "Connection to cua-driver lost (" + e.GetType().Name + "), result unknown"); }
        if (line == null) throw new UpstreamError("lost", "cua-driver closed without a response, result unknown");
        try { return JsonNode.Parse(line) as JsonObject ?? throw new UpstreamError("decode", "Response is not an object"); }
        catch (JsonException e) { throw new UpstreamError("decode", "Response unreadable: " + e.Message); }
    }

    /// Set up the control connection (session_begin) if none is alive. When it ends, the session counts as ended
    /// (the daemon then cleans up cursor, recording, config overrides) and the next call starts a new one.
    void Ensure()
    {
        if (Alive) return;
        CloseControl();
        tools = null; pxStarted = false;
        var p = Open();
        var w = new StreamWriter(p, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
        var r = new StreamReader(p, new UTF8Encoding(false), false, 4096, leaveOpen: true);
        try
        {
            w.WriteLine(new JsonObject { ["method"] = "session_begin", ["session_id"] = sid }.ToJsonString(JsonOpt));
            using var cts = new CancellationTokenSource(4000);
            var ack = r.ReadLineAsync(cts.Token).AsTask().GetAwaiter().GetResult();
            var o = ack == null ? null : JsonNode.Parse(ack) as JsonObject;
            if (o == null || (bool?)o["ok"] != true || (bool?)o["result"]?["session_begin"] != true)
                throw new UpstreamError("init", "cua-driver did not acknowledge session_begin: " + (ack ?? "(closed)"));
        }
        catch (UpstreamError) { p.Dispose(); throw; }
        catch (Exception e) { p.Dispose(); throw new UpstreamError("init", "session_begin failed (" + e.GetType().Name + ")"); }
        control = p;
        // park: reads until the daemon closes; Alive then becomes false
        controlRead = Task.Run(async () =>
        {
            try { string l; while ((l = await r.ReadLineAsync()) != null) { } } catch { }
            return (string)null;
        });
    }

    /// MCP tools/call via the daemon; returns the CallToolResult like the proxy (tool error = isError, not a JSON-RPC error).
    /// Transport errors throw UpstreamError (the caller turns it into JSON-RPC -32603 like the proxy).
    public JsonObject Call(string name, JsonObject args, int timeoutMs = 0)
    {
        Ensure();
        var a = args?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var k in a.Select(kv => kv.Key).Where(k => k.StartsWith('_')).ToList()) a.Remove(k);   // sanitize_reserved_args
        a.Remove("secret");   // kraft's own marker (client --secret-stdin, used for masking in kraft's log): the driver rejects it as unknown
        var resp = OneShot(new JsonObject { ["method"] = "call", ["name"] = name, ["args"] = a, ["session_id"] = sid },
                           timeoutMs > 0 ? timeoutMs : Config.UpstreamTimeoutMs);
        JsonObject result;
        if ((bool?)resp["ok"] == true)
            result = resp["result"]?.DeepClone() as JsonObject ?? new JsonObject { ["content"] = new JsonArray(), ["isError"] = false };
        else   // tool_error_result(msg, {exit_code})
            result = new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = (string)resp["error"] ?? "daemon reported failure" }),
                ["isError"] = true,
                ["structuredContent"] = new JsonObject { ["exit_code"] = resp["exit_code"]?.DeepClone() ?? 1 },
            };
        if ((bool?)result["isError"] == true) result["structuredContent"] = ErrorEnvelope(result["structuredContent"]);
        return result;
    }

    /// conforming_error_envelope (cua-driver-contract 0.34.0): error payload as an object with a refusal/status/code marker,
    /// otherwise code = tool_invocation_failed. That way the caller sees the same shape as with the proxy.
    static JsonObject ErrorEnvelope(JsonNode structured)
    {
        var o = structured switch
        {
            JsonObject x => (JsonObject)x.DeepClone(),
            null => new JsonObject(),
            _ => new JsonObject { ["detail"] = structured.DeepClone() },
        };
        if (o["refusal"] == null && o["status"] == null && o["code"] == null && !o.ContainsKey("refusal") && !o.ContainsKey("status") && !o.ContainsKey("code"))
            o["code"] = "tool_invocation_failed";
        return o;
    }

    /// Tool list in MCP format (converted like fetch_tools_list_from_daemon), once per session; null if unreachable.
    DateTime failedUntil;

    public JsonArray Tools()
    {
        if (tools != null && Alive) return tools;
        // do not wait 3 s for a dead pipe on every tools/list
        if (DateTime.UtcNow < failedUntil) return null;
        try
        {
            Ensure();
            var resp = OneShot(new JsonObject { ["method"] = "list", ["session_id"] = sid }, 20000);
            if ((bool?)resp["ok"] != true || resp["result"]?["tools"] is not JsonArray arr)
            { LastError = "list: " + ((string)resp["error"] ?? "no tools"); return null; }
            var res = new JsonArray();
            foreach (var t in arr.OfType<JsonObject>())
            {
                var e = new JsonObject
                {
                    ["name"] = t["name"]?.DeepClone(),
                    ["description"] = t["description"]?.DeepClone() ?? "",
                    ["inputSchema"] = t["input_schema"]?.DeepClone() ?? new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
                    ["annotations"] = new JsonObject
                    {
                        ["readOnlyHint"] = (bool?)t["read_only"] ?? false, ["destructiveHint"] = (bool?)t["destructive"] ?? false,
                        ["idempotentHint"] = (bool?)t["idempotent"] ?? false, ["openWorldHint"] = (bool?)t["open_world"] ?? false,
                    },
                };
                if (t["capabilities"] != null) e["capabilities"] = t["capabilities"].DeepClone();
                if (t["risk"] != null) e["risk"] = t["risk"].DeepClone();
                if (t["output_schema"] != null) e["outputSchema"] = t["output_schema"].DeepClone();
                res.Add(e);
            }
            tools = res;
            ListMeta = new JsonObject();
            foreach (var k in new[] { "capability_version", "schema_version" })
                if (resp["result"]?[k] is JsonNode v) ListMeta[k] = v.DeepClone();
            LastError = null;
        }
        catch (UpstreamError e) { LastError = e.Code + ": " + e.Message; tools = null; failedUntil = DateTime.UtcNow.AddSeconds(30); }
        return tools;
    }

    static bool IsDesktop(JsonObject a) =>
        (string)a?["scope"] == "desktop" || (string)a?["coordinate_frame"] == "desktop"
        || (a?["target"] is JsonObject t && (string)t["kind"] == "desktop");

    /// Arguments for the call; for desktop x/y without capture_id and without an explicit session, use the dedicated pixel session.
    public JsonObject DesktopPixelFix(string name, JsonObject args, out string note)
    {
        note = null;
        var a = args?.DeepClone() as JsonObject ?? new JsonObject();
        if (!PxTools.Contains(name) || !IsDesktop(a) || a["capture_id"] != null || a["session"] != null
            || (a["x"] == null && a["from_x"] == null && a["to_x"] == null)) return a;
        if (!pxStarted || !Alive)
        {
            var s = Call("start_session", new JsonObject { ["session"] = PxLabel }, 15000);
            pxStarted = (bool?)s["isError"] != true;
        }
        if (pxStarted)
        {
            a["session"] = PxLabel;
            note = "Desktop x/y sent as real screen pixels (dedicated driver session " + PxLabel + "); coordinates from a downscaled image only with capture_id";
        }
        else note = "start_session " + PxLabel + " failed, call unchanged: cua-driver may upscale x/y after a downscaled desktop image";
        return a;
    }

    void CloseControl()
    {
        try { control?.Dispose(); } catch { }
        control = null; controlRead = null;
    }

    public void Dispose()
    {
        // end the dedicated pixel session (also deletes its scaling entry), then close the control connection
        if (pxStarted && Alive) try { Call("end_session", new JsonObject { ["session"] = PxLabel }, 5000); } catch { }
        CloseControl();
    }
}

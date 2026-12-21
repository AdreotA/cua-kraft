using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace Kraft.Engine.Tests;

/// "kraft.exe mcp" as a separate process at medium integrity without administrator rights, spoken to over stdio like an
/// MCP client does. From an elevated test run the session's fixture window runs elevated: the unprivileged server
/// must report it as foreign_integrity at once instead of timing out.
[Collection("desktop")]
public class StdioTests
{
    readonly EngineSession s;
    public StdioTests(EngineSession s) { this.s = s; }

    sealed class Client : IDisposable
    {
        readonly MediumProcess.Handle h;
        readonly string dir;
        long id;

        public Client()
        {
            dir = Path.Combine(Path.GetTempPath(), "kraft-mcp-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            h = MediumProcess.Start(Paths.KraftExe, "mcp --allow kraft-fixture.exe --config-dir \"" + dir + "\"", dir, redirect: true);
            // stderr carries the start banner and diagnostics: drain it so the server never blocks on a full pipe
            _ = Task.Run(() => { try { while (h.StdErr.ReadLine() != null) { } } catch (IOException) { } });
        }

        public Process Process => h.Process;

        public JsonObject Rpc(string method, JsonObject p = null, int ms = 30_000)
        {
            var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method };
            if (p != null) req["params"] = p;
            h.StdIn.WriteLine(req.ToJsonString());
            var line = h.StdOut.ReadLineAsync();
            Assert.True(line.Wait(ms), method + ": no answer within " + ms + " ms");
            var resp = JsonNode.Parse(line.Result).AsObject();
            Assert.Equal(id, (long)resp["id"]);
            return resp;
        }

        public JsonObject Call(string tool, JsonObject args, out bool isError)
        {
            var r = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args })["result"];
            isError = r["isError"]?.GetValue<bool>() == true;
            return JsonNode.Parse((string)r["content"].AsArray().Last()["text"]).AsObject();
        }

        /// Closing stdin ends the server.
        public bool CloseAndWait(int ms)
        {
            h.StdIn.Close();
            return h.Process.WaitForExit(ms);
        }

        public void Dispose()
        {
            try { if (!h.Process.HasExited) h.Process.Kill(); } catch (InvalidOperationException) { }
            h.Process.WaitForExit(5000);
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void UnprivilegedServerAnswersActsAndExitsOnEndOfInput()
    {
        using var c = new Client();
        Assert.True(Kraft.Native.Integrity(c.Process.Id) is 0x2000 or Kraft.DecideWins.TokenUnreadable, "server is not at medium integrity");
        var init = c.Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
        Assert.Equal("cua-kraft", (string)init["result"]["serverInfo"]["name"]);
        var tools = c.Rpc("tools/list")["result"]["tools"].AsArray();
        Assert.Equal(Kraft.Tools.CoreNames.Count, tools.Count);

        using var medium = FixtureApp.Start("Kraft Fixture Medium", mediumIntegrity: true, rows: 50);
        var win = (long)medium.Hwnd;
        medium.Mark();
        c.Call("act", new JsonObject { ["window"] = win, ["target"] = new JsonObject { ["aid"] = "notes" }, ["action"] = "set_value", ["text"] = "from stdio" }, out bool e1);
        Assert.False(e1);
        c.Call("act", new JsonObject { ["window"] = win, ["target"] = new JsonObject { ["name"] = "Save", ["role"] = "Button" }, ["action"] = "invoke" }, out bool e2);
        Assert.False(e2);
        medium.WaitEvent("save:from stdio");

        var sw = Stopwatch.StartNew();
        Assert.True(c.CloseAndWait(10_000), "server did not exit after stdin closed");
        Assert.True(sw.ElapsedMilliseconds < 10_000);
    }

    [Fact]
    public void ElevatedWindowIsReportedAsForeignIntegrityAtOnce()
    {
        Assert.SkipUnless(MediumProcess.CallerElevated, "needs an elevated test run (the fixture window must run elevated)");
        using var c = new Client();
        c.Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
        var list = c.Call("windows", new JsonObject { ["process"] = "kraft-fixture.exe" }, out _);
        Assert.Contains("\"foreign\":true", list.ToJsonString());
        var sw = Stopwatch.StartNew();
        var r = c.Call("read", new JsonObject { ["window"] = s.Window }, out bool err);
        Assert.True(err);
        Assert.Equal("foreign_integrity", (string)r["code"]);
        Assert.False((bool)r["agent_elevated"]);
        Assert.False(string.IsNullOrEmpty((string)r["hint"]));
        Assert.True(sw.ElapsedMilliseconds < 2000, "foreign_integrity took " + sw.ElapsedMilliseconds + " ms");
    }
}

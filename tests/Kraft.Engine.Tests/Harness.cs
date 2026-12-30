using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Kraft;
using Microsoft.Win32.SafeHandles;
using Xunit;

namespace Kraft.Engine.Tests;

/// Paths of the programs under test: environment variables first, else the Release build output in the repository.
static class Paths
{
    public static string Repo
    {
        get
        {
            for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null; d = d.Parent)
                if (File.Exists(Path.Combine(d.FullName, "agent", "Kraft.csproj"))) return d.FullName;
            return null;
        }
    }

    static string Find(string env, params string[] relative)
    {
        if (Environment.GetEnvironmentVariable(env) is { Length: > 0 } p) return File.Exists(p) ? p : throw new FileNotFoundException(env + " points to a missing file", p);
        if (Repo is string r)
            foreach (var rel in relative)
                if (Path.Combine(r, rel) is var f && File.Exists(f)) return f;
        throw new FileNotFoundException("set " + env + " or build it first: " + string.Join(" | ", relative));
    }

    public static string Fixture => Find("KRAFT_FIXTURE", @"bench\fixture\bin\Release\net8.0-windows\kraft-fixture.exe");
    public static string KraftExe => Find("KRAFT_EXE", @"agent\bin\Release\net8.0-windows\win-x64\kraft.exe");
}

/// A running fixture window and its event log (written by the fixture itself, read outside the tool under test).
sealed class FixtureApp : IDisposable
{
    public readonly Process Process;
    public readonly IntPtr Hwnd;
    public readonly string LogFile;
    int seen;

    FixtureApp(Process p, IntPtr h, string log) { Process = p; Hwnd = h; LogFile = log; }

    public static FixtureApp Start(string title, bool mediumIntegrity = false, int rows = 2000, string mode = null, string exe = null)
    {
        var log = Path.Combine(Path.GetTempPath(), "kraft-fixture-" + Guid.NewGuid().ToString("N") + ".log");
        string args = "rows=" + rows + " \"title=" + title + "\" \"log=" + log + "\"" + (mode != null ? " mode=" + mode : "");
        var p = mediumIntegrity ? MediumProcess.Start(Paths.Fixture, args, null).Process : Process.Start(new ProcessStartInfo(exe ?? Paths.Fixture, args) { UseShellExecute = false });
        var app = new FixtureApp(p, IntPtr.Zero, log);
        try
        {
            app.WaitEvent("shown", 30_000);
            IntPtr h = IntPtr.Zero;
            for (var sw = Stopwatch.StartNew(); h == IntPtr.Zero && sw.ElapsedMilliseconds < 10_000; Thread.Sleep(50))
                h = TopLevel(p.Id, title);
            Assert.True(h != IntPtr.Zero, "fixture window not found");
            return new FixtureApp(p, h, log) { seen = app.seen };
        }
        catch { app.Dispose(); throw; }   // a fixture left running also keeps the test run from ending
    }

    internal static IntPtr TopLevel(int pid, string title)
    {
        IntPtr found = IntPtr.Zero;
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out uint owner);
            if (owner == pid && Native.IsWindowVisible(h) && Native.Text(h) == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public string[] Events()
    {
        for (int i = 0; ; i++)
        {
            try
            {
                return File.Exists(LogFile) ? File.ReadAllLines(LogFile).Select(l => l.Split(' ', 2)).Where(a => a.Length == 2).Select(a => a[1]).ToArray()
                                            : Array.Empty<string>();
            }
            catch (IOException) when (i < 20) { Thread.Sleep(10); }   // the fixture is appending right now
        }
    }

    /// Marks all events so far as seen; WaitEvent then looks only at newer ones.
    public void Mark() => seen = Events().Length;

    public string WaitEvent(string expected, int ms = 5000, object context = null)
    {
        string[] ev = Array.Empty<string>();
        for (var sw = Stopwatch.StartNew(); sw.ElapsedMilliseconds < ms; Thread.Sleep(25))
        {
            ev = Events();
            for (int i = seen; i < ev.Length; i++)
                if (ev[i] == expected) { seen = i + 1; return ev[i]; }
            if (Process.HasExited) break;   // it will not log anything any more
        }
        Assert.Fail("event '" + expected + "' not logged within " + ms + " ms; new events: [" + string.Join(", ", ev.Skip(seen)) + "]" + (context != null ? "; tool result: " + context : ""));
        return null;
    }

    public void Dispose()
    {
        try { if (!Process.HasExited) { Process.Kill(); Process.WaitForExit(5000); } } catch (Exception) { }
        try { File.Delete(LogFile); } catch (IOException) { }
    }
}

/// Starts a process at medium integrity without administrator group rights (like a normal user would), also from an
/// elevated test run: SaferComputeTokenFromLevel(NORMALUSER) plus the medium mandatory label, then CreateProcessAsUser.
/// From a non-elevated run the process gets the same token level as the caller.
static class MediumProcess
{
    public sealed class Handle
    {
        public Process Process;
        public StreamWriter StdIn;
        public StreamReader StdOut;
        public StreamReader StdErr;
    }

    const int SAFER_SCOPEID_USER = 2, SAFER_LEVELID_NORMALUSER = 0x20000, SAFER_LEVEL_OPEN = 1;
    const int TokenIntegrityLevel = 25, SE_GROUP_INTEGRITY = 0x20;
    const int STARTF_USESTDHANDLES = 0x100, CREATE_NO_WINDOW = 0x08000000, CREATE_UNICODE_ENVIRONMENT = 0x400;

    [StructLayout(LayoutKind.Sequential)] struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [StructLayout(LayoutKind.Sequential)] struct TOKEN_MANDATORY_LABEL { public IntPtr Sid; public int Attributes; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct STARTUPINFO
    {
        public int cb; public string lpReserved, lpDesktop, lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }
    [StructLayout(LayoutKind.Sequential)] struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SaferCreateLevel(int scope, int level, int openFlags, out IntPtr hLevel, IntPtr reserved);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SaferComputeTokenFromLevel(IntPtr hLevel, IntPtr inToken, out IntPtr outToken, int flags, IntPtr reserved);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SaferCloseLevel(IntPtr hLevel);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] static extern bool ConvertStringSidToSid(string sid, out IntPtr psid);
    [DllImport("advapi32.dll")] static extern int GetLengthSid(IntPtr sid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool SetTokenInformation(IntPtr token, int cls, ref TOKEN_MANDATORY_LABEL info, int len);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CreateProcessAsUser(IntPtr token, string app, System.Text.StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, int flags, IntPtr env, string cwd, ref STARTUPINFO si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CreatePipe(out SafeFileHandle read, out SafeFileHandle write, ref SECURITY_ATTRIBUTES sa, int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetHandleInformation(SafeHandle h, int mask, int flags);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

    public static bool CallerElevated => Native.OwnIntegrity() >= 0x3000;

    /// redirect: stdio pipes for a console program (kraft.exe mcp); otherwise a window program without redirection.
    public static Handle Start(string exe, string args, string cwd, bool redirect = false)
    {
        if (!SaferCreateLevel(SAFER_SCOPEID_USER, SAFER_LEVELID_NORMALUSER, SAFER_LEVEL_OPEN, out var level, IntPtr.Zero)) throw new Win32Exception();
        IntPtr token;
        try { if (!SaferComputeTokenFromLevel(level, IntPtr.Zero, out token, 0, IntPtr.Zero)) throw new Win32Exception(); }
        finally { SaferCloseLevel(level); }
        SafeFileHandle inR = null, inW = null, outR = null, outW = null, errR = null, errW = null;
        try
        {
            if (!ConvertStringSidToSid("S-1-16-8192", out var sid)) throw new Win32Exception();
            try
            {
                var tml = new TOKEN_MANDATORY_LABEL { Sid = sid, Attributes = SE_GROUP_INTEGRITY };
                if (!SetTokenInformation(token, TokenIntegrityLevel, ref tml, Marshal.SizeOf<TOKEN_MANDATORY_LABEL>() + GetLengthSid(sid))) throw new Win32Exception();
            }
            finally { LocalFree(sid); }
            var si = new STARTUPINFO { cb = Marshal.SizeOf<STARTUPINFO>() };
            if (redirect)
            {
                var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
                if (!CreatePipe(out inR, out inW, ref sa, 0) || !CreatePipe(out outR, out outW, ref sa, 0) || !CreatePipe(out errR, out errW, ref sa, 0)) throw new Win32Exception();
                // the parent's ends stay in the parent
                SetHandleInformation(inW, 1, 0); SetHandleInformation(outR, 1, 0); SetHandleInformation(errR, 1, 0);
                si.dwFlags = STARTF_USESTDHANDLES;
                si.hStdInput = inR.DangerousGetHandle(); si.hStdOutput = outW.DangerousGetHandle(); si.hStdError = errW.DangerousGetHandle();
            }
            var cmd = new System.Text.StringBuilder("\"" + exe + "\" " + args);
            if (!CreateProcessAsUser(token, exe, cmd, IntPtr.Zero, IntPtr.Zero, redirect, redirect ? CREATE_NO_WINDOW : 0, IntPtr.Zero, cwd, ref si, out var pi))
                throw new Win32Exception();
            CloseHandle(pi.hThread);
            var p = Process.GetProcessById(pi.dwProcessId);
            CloseHandle(pi.hProcess);
            var h = new Handle { Process = p };
            if (redirect)
            {
                inR.Dispose(); outW.Dispose(); errW.Dispose();
                h.StdIn = new StreamWriter(new FileStream(inW, FileAccess.Write), new System.Text.UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                h.StdOut = new StreamReader(new FileStream(outR, FileAccess.Read), new System.Text.UTF8Encoding(false));
                h.StdErr = new StreamReader(new FileStream(errR, FileAccess.Read), new System.Text.UTF8Encoding(false));
            }
            return h;
        }
        catch
        {
            foreach (var x in new[] { inR, inW, outR, outW, errR, errW }) x?.Dispose();
            throw;
        }
        finally { CloseHandle(token); }
    }
}

/// The agent in this test process, set up like "kraft.exe mcp" with a temporary configuration folder, plus one fixture
/// window. JSON-RPC requests go through Server.Handle exactly as the stdio and pipe servers pass them.
public sealed class EngineSession : IDisposable
{
    internal readonly FixtureApp App;
    internal readonly string ConfigDir;
    readonly Upstream up = new();
    long nextId;

    public EngineSession()
    {
        ConfigDir = Path.Combine(Path.GetTempPath(), "kraft-engine-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ConfigDir);
        File.WriteAllText(Path.Combine(ConfigDir, "config.json"), "{ \"allow\": [\"kraft-fixture.exe\"] }");
        Server.Local = true;
        Config.Dir = ConfigDir;
        Assert.Null(Server.Init(takeMutex: false, out _));
        App = FixtureApp.Start("Kraft Fixture Engine");
    }

    internal JsonObject Rpc(string method, JsonObject parameters = null)
    {
        var req = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = Interlocked.Increment(ref nextId), ["method"] = method };
        if (parameters != null) req["params"] = parameters;
        return Server.Handle(req, up);
    }

    /// Tool result as JSON (the last text content), isError, and raw MCP content parts.
    internal JsonObject CallWithContent(string tool, JsonObject args, out bool isError, out JsonArray content)
    {
        var resp = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = args });
        var result = resp["result"] as JsonObject ?? throw new Xunit.Sdk.XunitException("no result: " + resp.ToJsonString());
        isError = result["isError"]?.GetValue<bool>() == true;
        content = result["content"].AsArray();
        var text = content.Last()["text"].GetValue<string>();
        return JsonNode.Parse(text).AsObject();
    }

    /// Tool result as JSON (the last text content), isError as reported by the server.
    internal JsonObject Call(string tool, JsonObject args, out bool isError) =>
        CallWithContent(tool, args, out isError, out _);

    internal JsonObject Ok(string tool, JsonObject args)
    {
        var r = Call(tool, args, out bool err);
        Assert.False(err, tool + " failed: " + r.ToJsonString());
        return r;
    }

    internal long Window => (long)App.Hwnd;

    public void Dispose()
    {
        App.Dispose();
        up.Dispose();
        try { Directory.Delete(ConfigDir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

[CollectionDefinition("desktop", DisableParallelization = true)]
public sealed class DesktopCollection : ICollectionFixture<EngineSession> { }

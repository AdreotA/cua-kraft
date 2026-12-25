using System.Runtime.InteropServices;

namespace Kraft;

/// Out-of-context WinEvent hooks that wake waits and effect checks as soon as something happens, instead of sleeping a
/// fixed poll interval. One background thread owns every hook and pumps their messages (out-of-context hooks are
/// delivered to the installing thread's queue, asynchronously: a slow hook never blocks the program that raised the event).
///  - Global, always on: top-level window lifecycle (create/show/hide/destroy), foreground, dialog and menu start/end.
///  - Per process, only while an act is verified or a wait runs (Watch): all object events of that process except
///    location/caret/cursor noise, so "nothing happened" can be told apart from "something is still changing".
/// Events only wake and count; every decision is still taken from a real read of the state (windows, UIA, Win32).
static class WinEvents
{
    delegate void WinEventProc(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y; }

    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr mod, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] static extern bool UnhookWinEvent(IntPtr hook);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG m, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool PeekMessage(out MSG m, IntPtr h, uint min, uint max, uint remove);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG m);
    [DllImport("user32.dll")] static extern bool PostThreadMessage(uint tid, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    const uint WINEVENT_OUTOFCONTEXT = 0x0000, WINEVENT_SKIPOWNPROCESS = 0x0002;
    const uint EVENT_SYSTEM_FOREGROUND = 0x0003, EVENT_SYSTEM_MENUSTART = 0x0004, EVENT_SYSTEM_MENUPOPUPEND = 0x0007,
        EVENT_SYSTEM_DIALOGSTART = 0x0010, EVENT_SYSTEM_DIALOGEND = 0x0011;
    const uint EVENT_OBJECT_CREATE = 0x8000, EVENT_OBJECT_HIDE = 0x8003, EVENT_OBJECT_LOCATIONCHANGE = 0x800B, EVENT_OBJECT_END = 0x80FF;
    const int OBJID_WINDOW = 0, OBJID_CARET = -8, OBJID_CURSOR = -9, CHILDID_SELF = 0;
    const uint WM_APP_WATCH = 0x8001, WM_APP_UNWATCH = 0x8002;

    static readonly object gate = new();
    static readonly object start = new();
    static Thread thread;
    static uint tid;
    static volatile bool active;
    static WinEventProc globalProc, processProc;   // kept alive: the system calls them for the life of the hooks
    static long signal;                            // any wake-worthy event (window or watched process)
    static long windowTick;                        // time of the last top-level window / foreground / dialog / menu event
    static readonly Dictionary<int, Watched> watched = new();
    static readonly Dictionary<IntPtr, Watched> byHook = new();

    internal sealed class Watched
    {
        public int Pid, Refs;
        public IntPtr Hook;
        public long Seq, LastTick;
        public ManualResetEventSlim Ready = new();
    }

    /// Hooks installed and the pump running. False on a session without a desktop or if SetWinEventHook failed:
    /// callers then keep their plain poll intervals, nothing else changes.
    public static bool Active { get { Ensure(); return active; } }

    /// Milliseconds since the last event of a top-level window (any program); long.MaxValue if none yet.
    public static long SinceWindowMs { get { long t = Interlocked.Read(ref windowTick); return t == 0 ? long.MaxValue : Environment.TickCount64 - t; } }

    static void Ensure()
    {
        if (thread != null) return;
        lock (start)
        {
            if (thread != null) return;
            var ready = new ManualResetEventSlim();
            var t = new Thread(() => Pump(ready)) { IsBackground = true, Name = "kraft-winevents" };
            t.Start();
            ready.Wait(2000);
            thread = t;
        }
    }

    static void Pump(ManualResetEventSlim ready)
    {
        try
        {
            tid = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);   // creates this thread's message queue before anyone posts to it
            globalProc = OnGlobal;
            processProc = OnProcess;
            var h1 = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_DIALOGEND, IntPtr.Zero, globalProc, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            var h2 = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_HIDE, IntPtr.Zero, globalProc, 0, 0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
            active = h1 != IntPtr.Zero && h2 != IntPtr.Zero;
            if (!active)
            {
                if (h1 != IntPtr.Zero) UnhookWinEvent(h1);
                if (h2 != IntPtr.Zero) UnhookWinEvent(h2);
            }
        }
        catch { active = false; }
        finally { ready.Set(); }
        if (!active) return;
        while (GetMessage(out var m, IntPtr.Zero, 0, 0) > 0)
        {
            if (m.hwnd == IntPtr.Zero && m.message == WM_APP_WATCH) { Install((int)m.wParam); continue; }
            if (m.hwnd == IntPtr.Zero && m.message == WM_APP_UNWATCH) { Remove((int)m.wParam); continue; }
            TranslateMessage(ref m);
            DispatchMessage(ref m);
        }
    }

    static void Wake()
    {
        lock (gate) { signal++; Monitor.PulseAll(gate); }
    }

    static void OnGlobal(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (ev >= EVENT_OBJECT_CREATE)
        {
            // only windows themselves (not their content objects), and only top-level ones matter for open/close
            if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || hwnd == IntPtr.Zero) return;
            // a destroyed window has no ancestor any more (NULL): count it, it may be the top-level window that closed
            var top = Native.GetAncestor(hwnd, 2 /* GA_ROOT */);
            if (top != IntPtr.Zero && top != hwnd) return;
        }
        else if (ev is not (EVENT_SYSTEM_FOREGROUND or EVENT_SYSTEM_DIALOGSTART or EVENT_SYSTEM_DIALOGEND)
                 && (ev < EVENT_SYSTEM_MENUSTART || ev > EVENT_SYSTEM_MENUPOPUPEND)) return;
        Interlocked.Exchange(ref windowTick, Environment.TickCount64);
        Wake();
    }

    static void OnProcess(IntPtr hook, uint ev, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (ev == EVENT_OBJECT_LOCATIONCHANGE || idObject == OBJID_CARET || idObject == OBJID_CURSOR) return;
        Watched w;
        lock (gate) { if (!byHook.TryGetValue(hook, out w)) return; }
        Interlocked.Increment(ref w.Seq);
        Interlocked.Exchange(ref w.LastTick, Environment.TickCount64);
        Wake();
    }

    static void Install(int pid)
    {
        Watched w;
        lock (gate) { if (!watched.TryGetValue(pid, out w) || w.Hook != IntPtr.Zero) { w?.Ready.Set(); return; } }
        var h = SetWinEventHook(EVENT_OBJECT_CREATE, EVENT_OBJECT_END, IntPtr.Zero, processProc, (uint)pid, 0, WINEVENT_OUTOFCONTEXT);
        lock (gate)
        {
            w.Hook = h;
            if (h != IntPtr.Zero) byHook[h] = w;
        }
        w.Ready.Set();
    }

    static void Remove(int pid)
    {
        IntPtr h = IntPtr.Zero;
        lock (gate)
        {
            if (!watched.TryGetValue(pid, out var w) || w.Refs > 0) return;
            watched.Remove(pid);
            h = w.Hook;
            if (h != IntPtr.Zero) byHook.Remove(h);
        }
        if (h != IntPtr.Zero) UnhookWinEvent(h);
    }

    /// Object events of one process while the returned watch lives (reference counted per process).
    /// Null if hooks are not available.
    public static Watch WatchProcess(int pid)
    {
        if (pid <= 0 || !Active) return null;
        Watched w;
        bool post = false;
        lock (gate)
        {
            if (!watched.TryGetValue(pid, out w)) { watched[pid] = w = new Watched { Pid = pid }; post = true; }
            w.Refs++;
        }
        if (post && !PostThreadMessage(tid, WM_APP_WATCH, (IntPtr)pid, IntPtr.Zero)) w.Ready.Set();
        // installing takes well under a millisecond; never let a stuck pump delay the action
        // without a process hook (Hooked false) the watch still wakes on window events
        w.Ready.Wait(250);
        return new Watch(w);
    }

    public sealed class Watch : IDisposable
    {
        readonly Watched w;
        bool done;
        internal Watch(Watched w) { this.w = w; }
        /// A per-process hook is installed (events of the process are seen, so silence means silence).
        public bool Hooked => w.Hook != IntPtr.Zero;
        public long Seq => Interlocked.Read(ref w.Seq);
        /// Milliseconds since the last object event of the process; long.MaxValue if none yet.
        public long SinceLastMs { get { long t = Interlocked.Read(ref w.LastTick); return t == 0 ? long.MaxValue : Environment.TickCount64 - t; } }
        public void Dispose()
        {
            if (done) return;
            done = true;
            bool post;
            lock (gate) { w.Refs--; post = w.Refs == 0; }
            if (post) PostThreadMessage(tid, WM_APP_UNWATCH, (IntPtr)w.Pid, IntPtr.Zero);
        }
    }

    /// Watch of the process of whatever window a wait loop currently looks at (the window may appear or change later).
    public sealed class Holder : IDisposable
    {
        Watch w;
        int pid;
        public void Follow(int p)
        {
            if (p <= 0 || (w != null && pid == p)) return;
            w?.Dispose();
            w = WatchProcess(p);
            pid = p;
        }
        public void Dispose() { w?.Dispose(); w = null; }
    }

    /// Sleeps up to ms, but returns as soon as a window event or an event of a watched process arrives
    /// (plus settleMs, because events come in bursts and the state is complete only after the burst).
    /// Without hooks: plain Thread.Sleep(ms). Returns true if woken by an event.
    public static bool Sleep(int ms, int settleMs = 15)
    {
        if (ms <= 0) return false;
        if (!Active) { Thread.Sleep(ms); return false; }
        var sw = System.Diagnostics.Stopwatch.StartNew();
        bool woke = false;
        lock (gate)
        {
            long s0 = signal;
            while (signal == s0)
            {
                long left = ms - sw.ElapsedMilliseconds;
                if (left <= 0) break;
                Monitor.Wait(gate, (int)left);
            }
            woke = signal != s0;
        }
        if (woke && settleMs > 0)
        {
            long left = ms - sw.ElapsedMilliseconds;
            if (left > 0) Thread.Sleep((int)Math.Min(settleMs, left));
        }
        return woke;
    }
}

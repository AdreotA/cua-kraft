using System.Runtime.InteropServices;

namespace Kraft;

/// Win32 pointer, keyboard, focus, and user-activity primitives for visual/coordinate actions.
/// Foreground input uses SendInput with virtual-desktop physical coordinates and always verifies
/// that the target point belongs to the allowed target window before clicking.
static class NativeInput
{
    [StructLayout(LayoutKind.Sequential)]
    struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }

    [DllImport("user32.dll")] static extern uint SendInput(uint n, byte[] inputs, int size);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out Native.POINT pt);
    [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
    [DllImport("user32.dll")] static extern IntPtr WindowFromPoint(Native.POINT pt);
    [DllImport("user32.dll")] static extern IntPtr RealChildWindowFromPoint(IntPtr parent, Native.POINT pt);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] static extern uint GetTickCount();

    const int InputSize = 40;   // sizeof(INPUT) on x64
    const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010,
        MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    const uint WM_MOUSEMOVE = 0x0200, WM_LBUTTONDOWN = 0x0201, WM_LBUTTONUP = 0x0202, WM_LBUTTONDBLCLK = 0x0203,
        WM_RBUTTONDOWN = 0x0204, WM_RBUTTONUP = 0x0205, WM_MOUSEWHEEL = 0x020A, WM_MOUSEHWHEEL = 0x020E,
        WM_KEYDOWN = 0x0100, WM_KEYUP = 0x0101;

    /// Milliseconds since the last physical mouse or keyboard input in this desktop session; -1 if unavailable.
    public static long IdleMs()
    {
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref lii)) return -1;
        return unchecked(GetTickCount() - lii.dwTime);
    }

    public static Native.POINT? CursorPos() => GetCursorPos(out var pt) ? pt : null;

    /// Top-level window visually covering the physical screen point (sx, sy).
    public static IntPtr TopWindowAt(int sx, int sy)
    {
        var h = WindowFromPoint(new Native.POINT { X = sx, Y = sy });
        if (h == IntPtr.Zero) return IntPtr.Zero;
        var root = Native.GetAncestor(h, 2 /* GA_ROOT */);
        return root != IntPtr.Zero ? root : h;
    }

    /// Deepest child window of top at physical screen point (sx, sy), plus its client coordinates.
    public static IntPtr ChildAtScreen(IntPtr top, int sx, int sy, out Native.POINT client)
    {
        var target = top;
        for (int i = 0; i < 12; i++)
        {
            var pc = Native.ClientPoint(target, sx, sy);
            var child = RealChildWindowFromPoint(target, pc);
            if (child == IntPtr.Zero || child == target || !Native.IsWindowVisible(child)) break;
            target = child;
        }
        client = Native.ClientPoint(target, sx, sy);
        return target;
    }

    /// Brings hwnd to the foreground so SendInput reaches it. Returns whether hwnd (or a window of the same process)
    /// became foreground within 400 ms; prevFg records the previous foreground window for optional restoration.
    public static bool BringToFront(IntPtr hwnd, int pid, out IntPtr prevFg)
    {
        prevFg = Native.GetForegroundWindow();
        if (prevFg == hwnd) return true;
        SetForegroundWindow(hwnd);
        if (Native.GetForegroundWindow() != hwnd)
        {
            uint curTid = GetCurrentThreadId();
            uint fgTid = prevFg != IntPtr.Zero ? Native.GetWindowThreadProcessId(prevFg, out _) : 0;
            uint tgtTid = Native.GetWindowThreadProcessId(hwnd, out _);
            bool aFg = fgTid != 0 && fgTid != curTid && AttachThreadInput(curTid, fgTid, true);
            bool aTgt = tgtTid != 0 && tgtTid != curTid && tgtTid != fgTid && AttachThreadInput(curTid, tgtTid, true);
            try
            {
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (aTgt) AttachThreadInput(curTid, tgtTid, false);
                if (aFg) AttachThreadInput(curTid, fgTid, false);
            }
        }
        var dl = new Deadline(400);
        while (!dl.Over)
        {
            var fg = Native.GetForegroundWindow();
            if (fg == hwnd || (fg != IntPtr.Zero && Native.Pid(fg) == pid)) return true;
            Thread.Sleep(20);
        }
        var now = Native.GetForegroundWindow();
        return now == hwnd || (now != IntPtr.Zero && Native.Pid(now) == pid);
    }

    /// Restores the cursor and/or previous foreground window after a foreground visual action.
    public static void RestoreForeground(IntPtr prevFg, Native.POINT? prevCursor)
    {
        if (prevCursor is Native.POINT pt)
            try { SendMouseMove(pt.X, pt.Y); } catch { }
        if (prevFg != IntPtr.Zero && Native.IsWindow(prevFg) && Native.IsWindowVisible(prevFg) && !Native.IsIconic(prevFg))
        {
            try { BringToFront(prevFg, Native.Pid(prevFg), out _); } catch { }
        }
    }

    // ------------------------------------------------------------ SendInput builders

    static void WriteMouse(byte[] buf, int idx, int dx, int dy, uint data, uint flags)
    {
        int o = idx * InputSize;
        BitConverter.GetBytes(INPUT_MOUSE).CopyTo(buf, o);
        BitConverter.GetBytes(dx).CopyTo(buf, o + 8);
        BitConverter.GetBytes(dy).CopyTo(buf, o + 12);
        BitConverter.GetBytes(data).CopyTo(buf, o + 16);
        BitConverter.GetBytes(flags).CopyTo(buf, o + 20);
    }

    static void WriteKey(byte[] buf, int idx, ushort vk, ushort scan, uint flags)
    {
        int o = idx * InputSize;
        BitConverter.GetBytes(INPUT_KEYBOARD).CopyTo(buf, o);
        BitConverter.GetBytes(vk).CopyTo(buf, o + 8);
        BitConverter.GetBytes(scan).CopyTo(buf, o + 10);
        BitConverter.GetBytes(flags).CopyTo(buf, o + 12);
    }

    static (int ax, int ay) AbsPoint(int sx, int sy)
    {
        int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
        return DecideVisual.ToVirtualDesktop(sx, sy, vx, vy, vw, vh);
    }

    static void Dispatch(byte[] buf, uint count)
    {
        if (count == 0) return;
        uint sent = SendInput(count, buf, InputSize);
        if (sent != count)
            throw new ToolError("input_blocked", "SendInput delivered " + sent + " of " + count + " events (UIPI, lock screen, or desktop restriction)");
    }

    public static void SendMouseMove(int sx, int sy)
    {
        var (ax, ay) = AbsPoint(sx, sy);
        var buf = new byte[InputSize];
        WriteMouse(buf, 0, ax, ay, 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK);
        Dispatch(buf, 1);
    }

    public static void SendMouseClick(int sx, int sy, bool right, bool doubleClick)
    {
        var (ax, ay) = AbsPoint(sx, sy);
        uint down = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint up = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
        uint move = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

        var buf = new byte[3 * InputSize];
        WriteMouse(buf, 0, ax, ay, 0, move);
        WriteMouse(buf, 1, ax, ay, 0, down | move);
        WriteMouse(buf, 2, ax, ay, 0, up | move);
        Dispatch(buf, 3);

        if (doubleClick)
        {
            Thread.Sleep(45);
            var buf2 = new byte[2 * InputSize];
            WriteMouse(buf2, 0, ax, ay, 0, down | move);
            WriteMouse(buf2, 1, ax, ay, 0, up | move);
            Dispatch(buf2, 2);
        }
    }

    public static void SendMouseDrag(int x1, int y1, int x2, int y2, int steps = 12)
    {
        uint move = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        var (ax1, ay1) = AbsPoint(x1, y1);
        var start = new byte[2 * InputSize];
        WriteMouse(start, 0, ax1, ay1, 0, move);
        WriteMouse(start, 1, ax1, ay1, 0, MOUSEEVENTF_LEFTDOWN | move);
        Dispatch(start, 2);
        try
        {
            foreach (var (px, py) in DecideVisual.DragPoints(x1, y1, x2, y2, steps))
            {
                Thread.Sleep(12);
                var (ax, ay) = AbsPoint(px, py);
                var mv = new byte[InputSize];
                WriteMouse(mv, 0, ax, ay, 0, move);
                Dispatch(mv, 1);
            }
            Thread.Sleep(15);
        }
        finally
        {
            var (ax2, ay2) = AbsPoint(x2, y2);
            var up = new byte[InputSize];
            WriteMouse(up, 0, ax2, ay2, 0, MOUSEEVENTF_LEFTUP | move);
            try { SendInput(1, up, InputSize); } catch { }
        }
    }

    public static void SendMouseScroll(int sx, int sy, int deltaNotches, bool horizontal)
    {
        var (ax, ay) = AbsPoint(sx, sy);
        uint move = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        uint wheel = horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL;
        uint data = unchecked((uint)(deltaNotches * 120));
        var buf = new byte[2 * InputSize];
        WriteMouse(buf, 0, ax, ay, 0, move);
        WriteMouse(buf, 1, ax, ay, data, wheel);
        Dispatch(buf, 2);
    }

    public static void SendKeyChord(IReadOnlyList<DecideVisual.KeySpec> mods, DecideVisual.KeySpec mainKey)
    {
        var held = new List<DecideVisual.KeySpec>(mods.Count);
        try
        {
            foreach (var m in mods)
            {
                SendKeyEvent(m, keyUp: false);
                held.Add(m);
                Thread.Sleep(8);
            }
            SendKeyEvent(mainKey, keyUp: false);
            Thread.Sleep(15);
            SendKeyEvent(mainKey, keyUp: true);
        }
        finally
        {
            for (int i = held.Count - 1; i >= 0; i--)
            {
                try { SendKeyEvent(held[i], keyUp: true); } catch { }
            }
        }
    }

    static void SendKeyEvent(DecideVisual.KeySpec k, bool keyUp)
    {
        ushort scan = (ushort)(MapVirtualKeyW(k.Vk, 0 /* MAPVK_VK_TO_VSC */) & 0xFF);
        uint flags = (k.Extended ? KEYEVENTF_EXTENDEDKEY : 0u) | (keyUp ? KEYEVENTF_KEYUP : 0u);
        var buf = new byte[InputSize];
        WriteKey(buf, 0, k.Vk, scan, flags);
        Dispatch(buf, 1);
    }

    /// Sends Unicode text via SendInput (KEYEVENTF_UNICODE), translating \n to Return and \t to Tab.
    public static int SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        var norm = text.Replace("\r\n", "\n").Replace("\r", "\n");
        int count = 0;
        // Send in moderate batches so Windows input queue never overflows on long strings
        var batch = new List<(ushort vk, ushort scan, uint flags)>(64);
        void Flush()
        {
            if (batch.Count == 0) return;
            var buf = new byte[batch.Count * InputSize];
            for (int i = 0; i < batch.Count; i++)
                WriteKey(buf, i, batch[i].vk, batch[i].scan, batch[i].flags);
            Dispatch(buf, (uint)batch.Count);
            batch.Clear();
        }
        foreach (char ch in norm)
        {
            if (ch == '\n')
            {
                ushort sc = (ushort)(MapVirtualKeyW(0x0D, 0) & 0xFF);
                batch.Add((0x0D, sc, 0));
                batch.Add((0x0D, sc, KEYEVENTF_KEYUP));
            }
            else if (ch == '\t')
            {
                ushort sc = (ushort)(MapVirtualKeyW(0x09, 0) & 0xFF);
                batch.Add((0x09, sc, 0));
                batch.Add((0x09, sc, KEYEVENTF_KEYUP));
            }
            else
            {
                batch.Add((0, ch, KEYEVENTF_UNICODE));
                batch.Add((0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
            }
            count++;
            if (batch.Count >= 64) { Flush(); Thread.Sleep(5); }
        }
        Flush();
        return count;
    }

    // ------------------------------------------------------------ Background Win32 message input (no focus/cursor)

    public static IntPtr PostPointClick(IntPtr top, int sx, int sy, bool right, bool doubleClick, out Native.POINT client)
    {
        var hit = ChildAtScreen(top, sx, sy, out client);
        var lp = (IntPtr)(((client.Y & 0xFFFF) << 16) | (client.X & 0xFFFF));
        Native.PostMessage(hit, WM_MOUSEMOVE, IntPtr.Zero, lp);
        Native.PostMessage(hit, right ? WM_RBUTTONDOWN : WM_LBUTTONDOWN, (IntPtr)(right ? 0x2 : 0x1), lp);
        Native.PostMessage(hit, right ? WM_RBUTTONUP : WM_LBUTTONUP, IntPtr.Zero, lp);
        if (doubleClick && !right)
        {
            Thread.Sleep(25);
            Native.PostMessage(hit, WM_LBUTTONDBLCLK, (IntPtr)0x1, lp);
            Native.PostMessage(hit, WM_LBUTTONUP, IntPtr.Zero, lp);
        }
        return hit;
    }

    public static IntPtr PostPointMove(IntPtr top, int sx, int sy, out Native.POINT client)
    {
        var hit = ChildAtScreen(top, sx, sy, out client);
        var lp = (IntPtr)(((client.Y & 0xFFFF) << 16) | (client.X & 0xFFFF));
        Native.PostMessage(hit, WM_MOUSEMOVE, IntPtr.Zero, lp);
        return hit;
    }

    public static IntPtr PostPointScroll(IntPtr top, int sx, int sy, int deltaNotches, bool horizontal, out Native.POINT client)
    {
        var hit = ChildAtScreen(top, sx, sy, out client);
        var wp = (IntPtr)((deltaNotches * 120) << 16);
        var lp = (IntPtr)(((sy & 0xFFFF) << 16) | (sx & 0xFFFF));   // WM_MOUSEWHEEL uses screen coordinates in lParam
        Native.PostMessage(hit, horizontal ? WM_MOUSEHWHEEL : WM_MOUSEWHEEL, wp, lp);
        return hit;
    }

    public static void PostSingleKey(IntPtr hwnd, DecideVisual.KeySpec key)
    {
        uint scan = MapVirtualKeyW(key.Vk, 0 /* MAPVK_VK_TO_VSC */) & 0xFF;
        long lpDown = 1L | ((long)scan << 16) | (key.Extended ? (1L << 24) : 0L);
        long lpUp = lpDown | 0xC0000000L;
        Native.PostMessage(hwnd, WM_KEYDOWN, (IntPtr)key.Vk, (IntPtr)lpDown);
        Native.PostMessage(hwnd, WM_KEYUP, (IntPtr)key.Vk, (IntPtr)unchecked((int)lpUp));
    }
}

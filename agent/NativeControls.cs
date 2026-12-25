using System.Runtime.InteropServices;
using System.Text;

namespace Kraft;

/// Win32 common controls that UIA does not operate (or operates without telling the program): date/time picker,
/// tab control outside property sheets, list box rows, menu bar, mouse messages to one control in the background.
static partial class Native
{
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr hwnd, ref POINT pt);
    [DllImport("user32.dll")] static extern IntPtr GetMenu(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr RealChildWindowFromPoint(IntPtr parent, POINT pt);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetMenuStringW(IntPtr hmenu, uint item, StringBuilder sb, int max, uint flags);
    [DllImport("user32.dll")] static extern uint GetMenuState(IntPtr hmenu, uint item, uint flags);
    [DllImport("user32.dll")] static extern uint MapVirtualKeyW(uint code, uint type);

    /// Post a key press (down/up) to one control like the keyboard does: lParam with repeat count, scan code and the
    /// extended-key flag for navigation keys. Programs that inspect lParam ignored keys with lParam = 1 (measured
    /// 27.11.2026 in an MFC alarm viewer: the list selected the row, the detail view did not follow).
    public static void PostKey(IntPtr h, int vk)
    {
        long lp = KeyData(vk);
        PostMessage(h, 0x0100 /* WM_KEYDOWN */, (IntPtr)vk, (IntPtr)lp);
        PostMessage(h, 0x0101 /* WM_KEYUP */, (IntPtr)vk, (IntPtr)unchecked((int)(lp | 0xC0000000L)));
    }

    /// The same key press handed to the control itself, past the message loop of its program.
    public static bool SendKey(IntPtr h, int vk) =>
        TrySend(h, 0x0100, vk, KeyData(vk), 2000, out _) && TrySend(h, 0x0101, vk, unchecked((int)(KeyData(vk) | 0xC0000000L)), 2000, out _);

    static long KeyData(int vk)
    {
        uint scan = MapVirtualKeyW((uint)vk, 0 /* MAPVK_VK_TO_VSC */) & 0xFF;
        bool ext = vk is >= 0x21 and <= 0x28 or 0x2D or 0x2E;   // PgUp..Down arrows, Insert, Delete
        return 1 | (scan << 16) | (ext ? 1L << 24 : 0);
    }

    public const uint WM_NOTIFY = 0x004E, WM_SYSCOMMAND = 0x0112, SC_KEYMENU = 0xF100;
    public const uint DTM_GETSYSTEMTIME = 0x1001, DTM_SETSYSTEMTIME = 0x1002;
    public const uint TCM_SETCURFOCUS = 0x1300 + 48, TCM_GETITEMCOUNT = 0x1300 + 4;
    public const uint LB_SETCURSEL = 0x0186, LB_GETCURSEL = 0x0188, LB_GETTEXT = 0x0189, LB_GETTEXTLEN = 0x018A,
        LB_GETCOUNT = 0x018B, LB_FINDSTRINGEXACT = 0x01A2, LB_SETTOPINDEX = 0x0197;
    public const int LBN_SELCHANGE = 1;

    // ------------------------------------------------------------ memory in the target process

    /// Runs send(mem) with a buffer in the target process (initialized with buf), then reads the buffer back.
    /// send must return whether the message was DELIVERED in time (SendMessageTimeout != 0), not whether it succeeded:
    /// the buffer is freed only then (a late message would write into freed memory of the other program).
    static bool Remote(IntPtr hwnd, byte[] buf, Func<IntPtr, bool> send, out bool wow64)
    {
        wow64 = false;
        var proc = OpenProcess(0x0008 | 0x0020 | 0x0010 | 0x0400, false, Pid(hwnd));
        if (proc == IntPtr.Zero) return false;
        try
        {
            wow64 = IsWow64Process(proc, out var w) && w;
            var mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)buf.Length, 0x3000, 0x04);
            if (mem == IntPtr.Zero) return false;
            if (!WriteProcessMemory(proc, mem, buf, (UIntPtr)buf.Length, out _)) { VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000); return false; }
            if (!send(mem)) return false;   // not delivered in time: leave the memory (deliberate small leak)
            ReadProcessMemory(proc, mem, buf, (UIntPtr)buf.Length, out _);
            VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000);
            return true;
        }
        finally { CloseHandle(proc); }
    }

    public static bool Is32BitProcess(IntPtr hwnd)
    {
        var proc = OpenProcess(0x1000, false, Pid(hwnd));
        if (proc == IntPtr.Zero) return false;
        try { return IsWow64Process(proc, out var w) && w; }
        finally { CloseHandle(proc); }
    }

    // ------------------------------------------------------------ date/time picker (SysDateTimePick32)

    static byte[] SystemTime(DateTime t)
    {
        var b = new byte[16];
        ushort[] v = { (ushort)t.Year, (ushort)t.Month, (ushort)t.DayOfWeek, (ushort)t.Day, (ushort)t.Hour, (ushort)t.Minute, (ushort)t.Second, 0 };
        for (int i = 0; i < 8; i++) BitConverter.GetBytes(v[i]).CopyTo(b, i * 2);
        return b;
    }

    static DateTime? FromSystemTime(byte[] b, int o)
    {
        int U(int i) => BitConverter.ToUInt16(b, o + i * 2);
        try { return new DateTime(U(0), U(1), U(3), U(4), U(5), U(6)); } catch { return null; }
    }

    /// Current value; null = no date (DTS_SHOWNONE unchecked) or not readable.
    public static DateTime? DtpGet(IntPtr dtp)
    {
        var b = new byte[16];
        long r = -1;
        if (!Remote(dtp, b, mem => { bool ok = SendMessageTimeout(dtp, DTM_GETSYSTEMTIME, IntPtr.Zero, mem, SMTO_ABORTIFHUNG, 2000, out var rr) != IntPtr.Zero; r = (long)rr; return ok; }, out _))
            return null;
        return r == 0 /* GDT_VALID */ ? FromSystemTime(b, 0) : null;
    }

    /// Set the value so that the program learns it: DTM_SETSYSTEMTIME (tells the program nothing), then arrow keys to
    /// the control, which notifies its parent itself (DTN_DATETIMECHANGE).
    /// notified: false if the arrow keys could not bring the field back to exactly t (e.g. day 31 while the month field
    /// is selected: Up gives 28.02., Down 28.01.); then t is set again silently and the program may hold another value.
    public static bool DtpSet(IntPtr dtp, DateTime t, out string method, out bool notified)
    {
        method = "DTM_SETSYSTEMTIME";
        notified = false;
        bool set = false;
        if (!Remote(dtp, SystemTime(t), mem => { bool ok = SendMessageTimeout(dtp, DTM_SETSYSTEMTIME, IntPtr.Zero /* GDT_VALID */, mem, SMTO_ABORTIFHUNG, 2000, out var r) != IntPtr.Zero; set = ok && r != IntPtr.Zero; return ok; }, out _) || !set)
            return false;
        // The program learns about the value from DTN_DATETIMECHANGE, which only the control itself can send: Windows
        // refuses WM_NOTIFY from another process (access denied, measured 27.11.2026). An arrow key makes the control
        // change its selected field and notify its parent; Up, then Down back to the value. Keys are posted like real
        // ones. A picker that never had the focus has no selected field and ignores keys: then it gets a WM_SETFOCUS
        // message first (only the message, the real focus and the foreground do not change) and WM_KILLFOCUS after.
        bool At() => DtpGet(dtp) is DateTime g && g == t;
        bool Wait(Func<bool> c, int ms) { var d = Environment.TickCount64 + ms; while (Environment.TickCount64 < d) { if (c()) return true; Thread.Sleep(40); } return c(); }
        bool UpDown()
        {
            PostKey(dtp, 0x26);
            if (!Wait(() => !At(), 600)) return false;
            PostKey(dtp, 0x28);
            return Wait(At, 1500);
        }
        if (UpDown()) { method += " + VK_UP/VK_DOWN (DTN_DATETIMECHANGE by the control)"; notified = true; return true; }
        Send(dtp, 0x0007 /* WM_SETFOCUS */, 0, 0, 2000);
        bool ok = UpDown();
        Send(dtp, 0x0008 /* WM_KILLFOCUS */, 0, 0, 2000);
        if (ok) { method += " + WM_SETFOCUS + VK_UP/VK_DOWN (DTN_DATETIMECHANGE by the control)"; notified = true; return true; }
        // keys did not bring it back (range limit, field without arrows): value without notification
        Remote(dtp, SystemTime(t), mem => SendMessageTimeout(dtp, DTM_SETSYSTEMTIME, IntPtr.Zero, mem, SMTO_ABORTIFHUNG, 2000, out _) != IntPtr.Zero, out _);
        method += " (program not notified)";
        return At();
    }

    // ------------------------------------------------------------ list box (ListBox, not the ComboLBox of a combo box)

    public static int ListBoxCount(IntPtr lb) => (int)(long)Send(lb, LB_GETCOUNT, 0, 0, 2000);

    public static string ListBoxItem(IntPtr lb, int i)
    {
        int len = (int)(long)Send(lb, LB_GETTEXTLEN, i, 0, 2000);
        if (len < 0 || len > 4096) return null;
        var sb = new StringBuilder(len + 2);
        if (SendMessageTimeoutSb(lb, LB_GETTEXT, (IntPtr)i, sb, SMTO_ABORTIFHUNG, 2000, out var n) == IntPtr.Zero || (long)n < 0) return null;
        return sb.ToString();
    }

    /// LBS_MULTIPLESEL / LBS_EXTENDEDSEL: LB_SETCURSEL does not apply there.
    public static bool ListBoxMulti(IntPtr lb) => ((long)GetWindowLongPtr(lb, -16) & (0x0008 | 0x0800)) != 0;

    /// Owner-drawn list box without LBS_HASSTRINGS: LB_GETTEXT returns item data, not text.
    public static bool ListBoxNoStrings(IntPtr lb)
    {
        long st = (long)GetWindowLongPtr(lb, -16);
        return (st & (0x0010 | 0x0020)) != 0 && (st & 0x0040) == 0;
    }

    /// Choose a row like a click: LB_SETCURSEL, then LBN_SELCHANGE to the parent (LBS_NOTIFY lists tell the dialog).
    public static bool ListBoxChoose(IntPtr lb, int idx)
    {
        Send(lb, LB_SETCURSEL, idx, 0, 2000);
        if ((int)(long)Send(lb, LB_GETCURSEL, 0, 0, 2000) != idx) return false;
        if (((long)GetWindowLongPtr(lb, -16) & 0x0001 /* LBS_NOTIFY */) != 0)
            PostMessage(GetParent(lb), WM_COMMAND, (IntPtr)((LBN_SELCHANGE << 16) | (GetDlgCtrlID(lb) & 0xFFFF)), lb);
        return true;
    }

    // ------------------------------------------------------------ mouse messages to one control (no cursor, no foreground)

    /// Screen point (physical pixels, as UIA reports it) -> client coordinates of hwnd in the program's own units.
    public static POINT ClientPoint(IntPtr hwnd, int x, int y)
    {
        var pt = new POINT { X = x, Y = y };
        PhysicalToLogicalPointForPerMonitorDPI(hwnd, ref pt);
        ScreenToClient(hwnd, ref pt);
        return pt;
    }

    /// Center of a list view row's label in client coordinates (LVM_GETITEMRECT, LVIR_LABEL), exact also at row borders.
    public static POINT? ListViewRowClient(IntPtr lv, int idx)
    {
        var b = new byte[16];
        BitConverter.GetBytes(2 /* LVIR_LABEL */).CopyTo(b, 0);
        bool sent = false;
        if (!Remote(lv, b, mem => { bool ok = SendMessageTimeout(lv, LVM_GETITEMRECT, (IntPtr)idx, mem, SMTO_ABORTIFHUNG, 2000, out var r) != IntPtr.Zero; sent = ok && r != IntPtr.Zero; return ok; }, out _) || !sent)
            return null;
        int l = BitConverter.ToInt32(b, 0), t = BitConverter.ToInt32(b, 4), rr = BitConverter.ToInt32(b, 8), bo = BitConverter.ToInt32(b, 12);
        if (rr <= l || bo <= t) return null;
        return new POINT { X = l + Math.Min((rr - l) / 2, 30), Y = (t + bo) / 2 };
    }

    /// Center of a tree item's text in client coordinates (TVM_GETITEMRECT with the HTREEITEM in the buffer).
    public static POINT? TreeItemClient(IntPtr tree, IntPtr item)
    {
        var b = new byte[16];
        bool sent = false;
        bool wow = Is32BitProcess(tree);
        if (wow) BitConverter.GetBytes((int)(long)item).CopyTo(b, 0); else BitConverter.GetBytes((long)item).CopyTo(b, 0);
        if (!Remote(tree, b, mem => { bool ok = SendMessageTimeout(tree, 0x1100 + 4 /* TVM_GETITEMRECT */, (IntPtr)1, mem, SMTO_ABORTIFHUNG, 2000, out var r) != IntPtr.Zero; sent = ok && r != IntPtr.Zero; return ok; }, out _) || !sent)
            return null;
        int l = BitConverter.ToInt32(b, 0), t = BitConverter.ToInt32(b, 4), rr = BitConverter.ToInt32(b, 8), bo = BitConverter.ToInt32(b, 12);
        if (rr <= l || bo <= t) return null;
        return new POINT { X = (l + rr) / 2, Y = (t + bo) / 2 };
    }

    /// Post a click (button down/up) at a client point of the control; only as the last way to open a context menu
    /// (NM_RCLICK). Not reliable as a general click: in a test list a posted left click missed the row (27.11.2026).
    /// The real cursor is not moved; the program may read GetCursorPos for a context menu position (harmless).
    public static void PostClick(IntPtr hwnd, POINT p, bool right)
    {
        var lp = (IntPtr)(((p.Y & 0xFFFF) << 16) | (p.X & 0xFFFF));
        PostMessage(hwnd, 0x0200 /* WM_MOUSEMOVE */, IntPtr.Zero, lp);
        PostMessage(hwnd, right ? 0x0204u : 0x0201u, (IntPtr)(right ? 0x2 : 0x1), lp);
        PostMessage(hwnd, right ? 0x0205u : 0x0202u, IntPtr.Zero, lp);
    }

    /// Left click as mouse messages (MOUSEMOVE, LBUTTONDOWN with MK_LBUTTON, LBUTTONUP) to the window that contains the
    /// screen point (physical pixels): the given own window of the element if it has one, else the deepest child found from
    /// the top-level window. No real mouse movement, no foreground change. Returns the window hit and the client point.
    public static IntPtr ClickAtScreen(IntPtr top, IntPtr own, int x, int y, out POINT client)
    {
        var target = own != IntPtr.Zero && IsWindowVisible(own) ? own : top;
        if (target == top)
            for (int i = 0; i < 12; i++)
            {
                var pc = ClientPoint(target, x, y);
                var child = RealChildWindowFromPoint(target, pc);
                if (child == IntPtr.Zero || child == target) break;
                target = child;
            }
        client = ClientPoint(target, x, y);
        PostClick(target, client, false);
        return target;
    }

    /// All descendant windows in Z order (EnumChildWindows walks the whole subtree).
    public static List<IntPtr> Descendants(IntPtr parent)
    {
        var l = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) => { l.Add(h); return true; }, IntPtr.Zero);
        return l;
    }

    // ------------------------------------------------------------ menu bar of a window (HMENU from GetMenu)

    public record BarItem(int Pos, string Text, bool Disabled, bool Popup);

    /// Top-level entries of a Win32 menu bar, read natively (no UIA call into the program). Null: no Win32 menu bar.
    public static List<BarItem> MenuBar(IntPtr hwnd)
    {
        var hm = GetMenu(hwnd);
        if (hm == IntPtr.Zero) return null;
        int n = GetMenuItemCount(hm);
        if (n <= 0) return null;
        var l = new List<BarItem>();
        for (int i = 0; i < n; i++)
        {
            var sb = new StringBuilder(256);
            GetMenuStringW(hm, (uint)i, sb, 256, 0x400 /* MF_BYPOSITION */);
            uint st = GetMenuState(hm, (uint)i, 0x400);
            if (st == 0xFFFFFFFF) continue;
            l.Add(new BarItem(i, sb.ToString(), (st & 0x3) != 0, (st & 0x10 /* MF_POPUP */) != 0));
        }
        return l;
    }

    /// Open a menu of the menu bar like Alt+letter: WM_SYSCOMMAND SC_KEYMENU with the mnemonic. Opening executes nothing.
    public static void OpenBarMenu(IntPtr hwnd, char mnemonic) =>
        PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_KEYMENU, (IntPtr)char.ToLowerInvariant(mnemonic));

    [StructLayout(LayoutKind.Sequential)]
    struct GuiThreadInfo { public int cbSize, flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public RECT rcCaret; }
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiThreadInfo info);
    [DllImport("user32.dll")] static extern IntPtr GetSubMenu(IntPtr menu, int pos);

    /// Open the menu bar entry at pos like Alt, Right arrow (pos times), Down arrow. The keys are only sent once the program
    /// is in menu mode, otherwise they would move a selection in its window. False: no menu mode within ms, no key sent.
    public static bool OpenBarMenuAt(IntPtr hwnd, int pos, int ms)
    {
        var thread = GetWindowThreadProcessId(hwnd, out _);
        PostMessage(hwnd, WM_SYSCOMMAND, (IntPtr)SC_KEYMENU, IntPtr.Zero);
        var end = Environment.TickCount64 + ms;
        while (true)
        {
            var g = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
            if (GetGUIThreadInfo(thread, ref g) && (g.flags & 0x4 /* GUI_INMENUMODE */) != 0 && g.menuOwner == hwnd) break;
            if (Environment.TickCount64 > end) return false;
            Thread.Sleep(20);
        }
        for (int i = 0; i <= pos; i++)
        {
            var vk = (IntPtr)(i < pos ? 0x27 : 0x28);
            PostMessage(hwnd, 0x0100, vk, IntPtr.Zero);
            PostMessage(hwnd, 0x0101, vk, (IntPtr)unchecked((int)0xC0000001));
        }
        return true;
    }

    /// Does the popup show the menu of the menu bar entry at pos? Null: the popup did not tell its menu within 1 s.
    /// A new popup can answer 0 for a moment. Only the low 32 bits of a menu handle count (32-bit programs).
    public static bool? IsBarPopup(IntPtr hwnd, int pos, IntPtr popup)
    {
        var end = Environment.TickCount64 + 1000;
        IntPtr shown;
        while ((shown = Send(popup, MN_GETHMENU, 0, 0, 1000)) == IntPtr.Zero)
        {
            if (Environment.TickCount64 > end) return null;
            Thread.Sleep(50);
        }
        return unchecked((int)(long)shown) == unchecked((int)(long)GetSubMenu(GetMenu(hwnd), pos));
    }
}

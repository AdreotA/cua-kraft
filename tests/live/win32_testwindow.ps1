# Win32 test window for tests/live/lists_combo_menu.py: real Win32 control classes (SysListView32, ComboBox, Static, Edit)
# and a Win32 menu bar, as in older MFC programs. Start it with the 32-bit PowerShell to test the WOW64 paths:
#   C:\Windows\SysWOW64\WindowsPowerShell\v1.0\powershell.exe -NoProfile -ExecutionPolicy Bypass -File win32_testwindow.ps1
# Contents:
#   ListView #1000 "rows" with 120 rows ("2000 »", "2001", ... ; 2 columns), row "2001" selected at start
#   ListView #1001 with 3 rows (second list: within {role:"List"} is ambiguous)
#   ComboBox #1007 (drop-down list) "1 All", "10 testint", "11 XBC_Test"; CBN_SELCHANGE writes the choice into Static #1180
#   Static "Suffix for name:" left of Edit #1152, help text Static right of it, created between them (tab order)
#   Menu "Actions": "Trigger..." (question box Yes/No; Yes writes "triggered <row>" into #1180), "Configure..." (starts a
#   second process of this script with -Child: window "Test configurator"), "Info" (modal message box)
# Added for tests/live/findings_062.py (all reactions write fixed text into Static #1190 "react"):
#   DateTimePicker #1300 (date) and #1301 (time), start value 2026-01-15 10:00:00; DTN_DATETIMECHANGE -> "date 1300 = ..." / "time 1301 = ..."
#   Tab control #1400 (plain child, no property sheet) "General", "Network", "Extras"; TCN_SELCHANGE -> "tab = <name>"
#   ComboBox #1500 (editable, CBS_DROPDOWN): CBN_SELCHANGE -> "combo1500 sel = ..", CBN_EDITCHANGE -> "combo1500 edit = .."
#   ComboBox #1501 (drop-down list) "00".."59": CBN_SELCHANGE -> "minute = .."
#   ComboBox #1502 (drop-down list) "None", "Trigger": reacts ONLY to CBN_SELENDOK (code 9), enabling Edit #1503 -> "combo1502 ok = .."
#   Edit #1504 (ES_READONLY, "fixed"): set_value/type must report read_only without overwriting it
#   ListView #1600 "B1".."B5": reacts ONLY to user input: NM_CLICK ("click B<n>"), a selection after LVN_KEYDOWN ("key B<n>") and NM_RCLICK (TrackPopupMenu: Details, Remove (grayed),
#     More > Info A, Info B -> "ctx <name> B<n>"); LVN_ITEMCHANGED and WM_CONTEXTMENU (Shift+F10) are deliberately not handled
#   ListBox #1700 with 2000 entries "0001".."2000": LBN_SELCHANGE -> "lb = <text>"
#   Buttons "Start" #1800 (timer 2.5 s, then enables) and "Delayed OK" #1801 (disabled at start; click -> "delayed ok", disables again)
#   Button "Late window" #1802: second process with -Late, shows "Late child window" after 4 s
#   Menu "Extras": "Slow dialog..." (modal box "Slow dialog" after 4.3 s)
# Added for the findings of 30.11. to 04.12.2026:
#   Button "Copy" #1803: writes "kraft clipboard test" to the clipboard, nothing else changes in the window
#   Button "Busy" #1804: 3 s after the click the window does not answer for 6 s (Sleep on the UI thread), then "busy done"
#   Rich edit #1805 (RICHEDIT50W, multi-line): EN_CHANGE -> "rich changed"
# Nothing is written to disk; closing the window ends the process.
param([switch]$Child, [switch]$Late)
$src = @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
public static class KraftTestWindow
{
    delegate IntPtr WndProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASS { public uint style; public WndProc proc; public int cls, wnd; public IntPtr inst, icon, cursor, bg; public string menu, name; }
    [StructLayout(LayoutKind.Sequential)] struct MSG { public IntPtr h; public uint m; public IntPtr w, l; public uint t; public int x, y; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LVITEM { public uint mask; public int iItem, iSubItem; public uint state, stateMask; public string pszText; public int cchTextMax, iImage; public IntPtr lParam; public int iIndent, iGroupId; public uint cColumns; public IntPtr puColumns, piColFmt; public int iGroup; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LVCOLUMN { public uint mask; public int fmt, cx; public string pszText; public int cchTextMax, iSubItem, iImage, iOrder, cxMin, cxDefault, cxIdeal; }
    [StructLayout(LayoutKind.Sequential)] struct INITCC { public int size, icc; }
    [StructLayout(LayoutKind.Sequential)] struct TCITEM { public uint mask, dwState, dwStateMask; public IntPtr pszText; public int cchTextMax, iImage; public IntPtr lParam; }
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int x, y; }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClassW(ref WNDCLASS c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowExW(int ex, string cls, string title, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr p);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProcW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern int GetMessageW(out MSG m, IntPtr h, uint a, uint b);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG m);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessageW(ref MSG m);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, string l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, ref LVITEM l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, ref LVCOLUMN l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, StringBuilder l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetWindowTextW(IntPtr h, string s);
    [DllImport("user32.dll")] static extern IntPtr CreateMenu();
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr m, uint f, IntPtr id, string s);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int MessageBoxW(IntPtr h, string t, string c, uint f);
    [DllImport("kernel32.dll")] static extern IntPtr GetModuleHandleW(IntPtr n);
    [DllImport("comctl32.dll")] static extern bool InitCommonControlsEx(ref INITCC i);
    [DllImport("user32.dll")] static extern IntPtr GetStockObject(int i);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, uint m, IntPtr w, ref TCITEM l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextW(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern bool EnableWindow(IntPtr h, bool e);
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll")] static extern IntPtr SetClipboardData(uint f, IntPtr d);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint f, UIntPtr n);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryW(string n);
    static void CopyText(IntPtr h, string t)
    {
        if (!OpenClipboard(h)) return;
        EmptyClipboard();
        var g = GlobalAlloc(0x2 /* GMEM_MOVEABLE */, (UIntPtr)((t.Length + 1) * 2));
        var p = GlobalLock(g);
        Marshal.Copy((t + "\0").ToCharArray(), 0, p, t.Length + 1);
        GlobalUnlock(g);
        SetClipboardData(13 /* CF_UNICODETEXT */, g);
        CloseClipboard();
    }
    [DllImport("user32.dll")] static extern IntPtr SetTimer(IntPtr h, IntPtr id, uint ms, IntPtr proc);
    [DllImport("user32.dll")] static extern bool KillTimer(IntPtr h, IntPtr id);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr m, uint f, int x, int y, int r, IntPtr h, IntPtr rc);

    const uint WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000, WS_BORDER = 0x00800000, WS_VSCROLL = 0x00200000, WS_TABSTOP = 0x00010000,
        WS_OVERLAPPEDWINDOW = 0x00CF0000;
    static WndProc keep;
    static IntPtr main, info, lv1, react, btnDelayed, editSelEndOk;
    static string lastSel1500 = "";
    static readonly string[] tabNames = { "General", "Network", "Extras" };
    static string scriptPath;

    static IntPtr Ctl(string cls, string text, uint style, int x, int y, int w, int h, int id)
    {
        return CreateWindowExW(cls == "Edit" ? 0x200 : 0, cls, text, WS_CHILD | WS_VISIBLE | style, x, y, w, h, main, (IntPtr)id, GetModuleHandleW(IntPtr.Zero), IntPtr.Zero);
    }

    static IntPtr List(int id, int x, int y, int w, int h, string[] rows)
    {
        var lv = Ctl("SysListView32", "", WS_BORDER | WS_TABSTOP | 0x1 /* LVS_REPORT */ | 0x4 /* SINGLESEL */ | 0x8 /* SHOWSELALWAYS */, x, y, w, h, id);
        var c0 = new LVCOLUMN { mask = 0x2 | 0x4, cx = 110, pszText = "Number" };
        SendMessageW(lv, 0x1061 /* LVM_INSERTCOLUMNW */, (IntPtr)0, ref c0);
        var c1 = new LVCOLUMN { mask = 0x2 | 0x4 | 0x8, cx = 160, pszText = "Text", iSubItem = 1 };
        SendMessageW(lv, 0x1061, (IntPtr)1, ref c1);
        for (int i = 0; i < rows.Length; i++)
        {
            var it = new LVITEM { mask = 0x1, iItem = i, pszText = rows[i] };
            SendMessageW(lv, 0x104D /* LVM_INSERTITEMW */, IntPtr.Zero, ref it);
            var sub = new LVITEM { mask = 0x1, iItem = i, iSubItem = 1, pszText = "entry " + rows[i] };
            SendMessageW(lv, 0x1074 /* LVM_SETITEMTEXTW */, (IntPtr)i, ref sub);
        }
        return lv;
    }

    static string SelectedRow()
    {
        int i = (int)SendMessageW(lv1, 0x100C /* LVM_GETNEXTITEM */, (IntPtr)(-1), (IntPtr)2);
        if (i < 0) return "(none)";
        // LVM_GETITEMTEXTW needs a buffer pointer: a second struct with an unmanaged buffer
        IntPtr buf = Marshal.AllocHGlobal(512);
        try
        {
            var raw = new LVITEMRAW { iSubItem = 0, pszText = buf, cchTextMax = 256 };
            SendMessageRaw(lv1, 0x1073 /* LVM_GETITEMTEXTW */, (IntPtr)i, ref raw);
            return Marshal.PtrToStringUni(buf);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
    [StructLayout(LayoutKind.Sequential)]
    struct LVITEMRAW { public uint mask; public int iItem, iSubItem; public uint state, stateMask; public IntPtr pszText; public int cchTextMax, iImage; public IntPtr lParam; }
    [DllImport("user32.dll", EntryPoint = "SendMessageW")] static extern IntPtr SendMessageRaw(IntPtr h, uint m, IntPtr w, ref LVITEMRAW l);

    static void React(string s) { SetWindowTextW(react, s); }

    static string ComboSel(IntPtr cb)
    {
        int sel = (int)SendMessageW(cb, 0x0147 /* CB_GETCURSEL */, IntPtr.Zero, IntPtr.Zero);
        var sb = new StringBuilder(256);
        SendMessageW(cb, 0x0148 /* CB_GETLBTEXT */, (IntPtr)sel, sb);
        return sb.ToString();
    }

    // NMHDR {HWND hwndFrom; UINT_PTR idFrom; UINT code}: 12 bytes in a 32-bit, 24 bytes (padded) in a 64-bit process
    static IntPtr Notify(IntPtr h, IntPtr w, IntPtr l)
    {
        int code = Marshal.ReadInt32(l, 2 * IntPtr.Size);
        int hdr = IntPtr.Size == 8 ? 24 : 12;
        int id = (int)(long)Marshal.ReadIntPtr(l, IntPtr.Size);
        if (id == 1600 && codes1600.Length < 120) { codes1600 += code + " "; SetWindowTextW(codesStatic, codes1600); }   // diagnostics: #1191
        if (code == -759 /* DTN_DATETIMECHANGE */ && (id == 1300 || id == 1301))
        {
            // NMDATETIMECHANGE: NMHDR, int dwFlags, SYSTEMTIME st (8 x ushort: year, month, dow, day, hour, minute, second, ms)
            int o = hdr + 4;
            int y = Marshal.ReadInt16(l, o), mo = Marshal.ReadInt16(l, o + 2), d = Marshal.ReadInt16(l, o + 6),
                hh = Marshal.ReadInt16(l, o + 8), mi = Marshal.ReadInt16(l, o + 10), ss = Marshal.ReadInt16(l, o + 12);
            if (id == 1300) React(string.Format("date 1300 = {0:D4}-{1:D2}-{2:D2}", y, mo, d));
            else React(string.Format("time 1301 = {0:D2}:{1:D2}:{2:D2}", hh, mi, ss));
        }
        else if (id == 1400 && code == -551 /* TCN_SELCHANGE */)
        {
            int sel = (int)SendMessageW(GetTab(), 0x130B /* TCM_GETCURSEL */, IntPtr.Zero, IntPtr.Zero);
            if (sel >= 0 && sel < tabNames.Length) React("tab = " + tabNames[sel]);
        }
        else if (id == 1600 && code == -155 /* LVN_KEYDOWN */) { keyPending = true; }
        else if (id == 1600 && code == -101 /* LVN_ITEMCHANGED */)
        {
            // like a program that reacts to user input only: a selection change right after a key press counts,
            // a change made with LVM_SETITEMSTATE alone does not. NMLISTVIEW: NMHDR, int iItem, int iSubItem, UINT uNewState
            int item = Marshal.ReadInt32(l, hdr);
            int ns = Marshal.ReadInt32(l, hdr + 8);
            if (keyPending && item >= 0 && (ns & 0x2) != 0) { keyPending = false; React("key B" + (item + 1)); }
        }
        else if (id == 1600 && (code == -2 /* NM_CLICK */ || code == -5 /* NM_RCLICK */))
        {
            // NMITEMACTIVATE: NMHDR, int iItem, int iSubItem, ...
            int item = Marshal.ReadInt32(l, hdr);
            if (item < 0) return IntPtr.Zero;
            string row = "B" + (item + 1);
            if (code == -2) { React("click " + row); return IntPtr.Zero; }
            var pop = CreatePopupMenu();
            AppendMenuW(pop, 0, (IntPtr)3001, "Details");
            AppendMenuW(pop, 0x1 /* GRAYED */, (IntPtr)3002, "Remove");
            var more = CreatePopupMenu();
            AppendMenuW(more, 0, (IntPtr)3003, "Info A");
            AppendMenuW(more, 0, (IntPtr)3004, "Info B");
            AppendMenuW(pop, 0x10, more, "More");
            POINT pt; GetCursorPos(out pt);
            int cmd = TrackPopupMenu(pop, 0x100 /* RETURNCMD */ | 0x2 /* RIGHTBUTTON */, pt.x, pt.y, 0, h, IntPtr.Zero);
            DestroyMenu(pop);
            string name = cmd == 3001 ? "Details" : cmd == 3003 ? "Info A" : cmd == 3004 ? "Info B" : null;
            if (name != null) React("ctx " + name + " " + row);
        }
        // TCN_SELCHANGING (-552): allowed (0); LVN_ITEMCHANGED and everything else: ignored
        return IntPtr.Zero;
    }

    static bool keyPending;
    static string codes1600 = "";
    static IntPtr codesStatic;
    static IntPtr GetTab() { return tab; }
    static IntPtr tab;

    static IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l)
    {
        if (m == 0x0111 /* WM_COMMAND */)
        {
            int id = (int)((long)w & 0xFFFF), code = (int)(((long)w >> 16) & 0xFFFF);
            if (id == 1007 && code == 1 /* CBN_SELCHANGE */)
            {
                int sel = (int)SendMessageW(l, 0x0147, IntPtr.Zero, IntPtr.Zero);
                var sb = new StringBuilder(256);
                SendMessageW(l, 0x0148, (IntPtr)sel, sb);
                SetWindowTextW(info, "Group '" + sb + "' contains:");
            }
            else if (id == 2001)
            {
                var row = SelectedRow();
                if (MessageBoxW(h, "Trigger alarm " + row + "?", "Question", 0x4 /* YESNO */ | 0x20) == 6) SetWindowTextW(info, "triggered " + row);
                else SetWindowTextW(info, "not triggered (" + row + ")");
            }
            else if (id == 2002)
                Process.Start(Process.GetCurrentProcess().MainModule.FileName, "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\" -Child");
            else if (id == 2003) MessageBoxW(h, "Info box of the test window", "Information", 0x40);
            else if (id == 2010) { System.Threading.Thread.Sleep(4300); MessageBoxW(h, "Slow dialog box of the test window", "Slow dialog", 0x40); }
            else if (id == 1500 && code == 1 /* CBN_SELCHANGE */) { lastSel1500 = ComboSel(l); React("combo1500 sel = " + lastSel1500); }
            else if (id == 1500 && code == 5 /* CBN_EDITCHANGE */)
            {
                var sb = new StringBuilder(256);
                GetWindowTextW(l, sb, 256);
                if (sb.ToString() != lastSel1500) React("combo1500 edit = " + sb);
            }
            else if (id == 1501 && code == 1) React("minute = " + ComboSel(l));
            else if (id == 1502 && code == 9 /* CBN_SELENDOK */)
            {
                string s = ComboSel(l);
                EnableWindow(editSelEndOk, s == "Trigger");
                React("combo1502 ok = " + s);
            }
            else if (id == 1700 && code == 1 /* LBN_SELCHANGE */)
            {
                int sel = (int)SendMessageW(l, 0x0188 /* LB_GETCURSEL */, IntPtr.Zero, IntPtr.Zero);
                var sb = new StringBuilder(256);
                SendMessageW(l, 0x0189 /* LB_GETTEXT */, (IntPtr)sel, sb);
                React("lb = " + sb);
            }
            else if (id == 1800 && code == 0 /* BN_CLICKED */) { EnableWindow(btnDelayed, false); SetTimer(h, (IntPtr)2, 2500, IntPtr.Zero); }
            else if (id == 1801 && code == 0) { React("delayed ok"); EnableWindow(btnDelayed, false); }
            else if (id == 1803 && code == 0) CopyText(h, "kraft clipboard test");
            else if (id == 1804 && code == 0) SetTimer(h, (IntPtr)3, 3000, IntPtr.Zero);
            else if (id == 1805 && code == 0x0300 /* EN_CHANGE */) React("rich changed");
            else if (id == 1802 && code == 0)
                Process.Start(Process.GetCurrentProcess().MainModule.FileName, "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\" -Late");
            return IntPtr.Zero;
        }
        if (m == 0x0113 /* WM_TIMER */ && (int)w == 3) { KillTimer(h, (IntPtr)3); System.Threading.Thread.Sleep(6000); React("busy done"); return IntPtr.Zero; }
        if (m == 0x0113 /* WM_TIMER */ && (int)w == 2) { KillTimer(h, (IntPtr)2); EnableWindow(btnDelayed, true); return IntPtr.Zero; }
        if (m == 0x004E /* WM_NOTIFY */) return Notify(h, w, l);
        if (m == 0x0002 /* WM_DESTROY */) { PostQuitMessage(0); return IntPtr.Zero; }
        return DefWindowProcW(h, m, w, l);
    }

    public static void Run(string path, bool child, bool late)
    {
        if (late) { System.Threading.Thread.Sleep(4000); child = true; }
        scriptPath = path;
        var icc = new INITCC { size = 8, icc = 0x1 | 0x8 | 0x100 | 0x4000 };
        InitCommonControlsEx(ref icc);
        keep = Proc;
        var wc = new WNDCLASS { proc = keep, inst = GetModuleHandleW(IntPtr.Zero), bg = (IntPtr)16, name = "KraftTestWindow" };
        RegisterClassW(ref wc);
        IntPtr bar = IntPtr.Zero;
        if (!child)
        {
            bar = CreateMenu();
            var a = CreatePopupMenu();
            AppendMenuW(a, 0, (IntPtr)2001, "&Trigger...\tF5");
            AppendMenuW(a, 0, (IntPtr)2002, "&Configure...");
            AppendMenuW(a, 0x800, IntPtr.Zero, null);
            AppendMenuW(a, 0x1 /* GRAYED */, (IntPtr)2004, "Evaluation");
            AppendMenuW(bar, 0x10 /* POPUP */, a, "&Actions");
            var hp = CreatePopupMenu();
            AppendMenuW(hp, 0, (IntPtr)2003, "&Info");
            AppendMenuW(bar, 0x10, hp, "&Help");
            var ex = CreatePopupMenu();
            AppendMenuW(ex, 0, (IntPtr)2010, "&Slow dialog...");
            AppendMenuW(bar, 0x10, ex, "&Extras");
        }
        main = CreateWindowExW(0, "KraftTestWindow", late ? "Late child window" : child ? "Test configurator" : "kraft test window (lists, combo, menu)",
            WS_OVERLAPPEDWINDOW | WS_VISIBLE, child ? 520 : 0, child ? 120 : 0, child ? 360 : 1024, child ? 200 : 740, IntPtr.Zero, bar, wc.inst, IntPtr.Zero);
        if (!child)
        {
            var rows = new string[120];
            rows[0] = "2000 \u00bb";
            for (int i = 1; i < 6; i++) rows[i] = (2000 + i).ToString();
            for (int i = 6; i < 120; i++) rows[i] = (7000 + i - 5).ToString();
            Ctl("Static", "Rows:", 0, 10, 10, 120, 18, 1179);
            lv1 = List(1000, 10, 30, 300, 330, rows);
            var st = new LVITEMRAW { state = 0x3, stateMask = 0x3 };
            SendMessageRaw(lv1, 0x102B /* LVM_SETITEMSTATE */, (IntPtr)1, ref st);   // "2001" selected
            List(1001, 330, 30, 400, 110, new[] { "A1", "A2", "A3" });
            Ctl("Static", "Group:", 0, 330, 160, 80, 18, 1178);
            var cb = Ctl("ComboBox", "", WS_VSCROLL | WS_TABSTOP | 0x3 /* CBS_DROPDOWNLIST */, 420, 156, 220, 200, 1007);
            foreach (var s in new[] { "1 All", "10 testint", "11 XBC_Test" }) SendMessageW(cb, 0x0143 /* CB_ADDSTRING */, IntPtr.Zero, s);
            SendMessageW(cb, 0x014E, (IntPtr)1, IntPtr.Zero);
            info = Ctl("Static", "Group '10 testint' contains:", 0, 330, 190, 400, 18, 1180);
            Ctl("Static", "Suffix for name:", 0, 330, 240, 110, 18, 1150);
            Ctl("Static", "The suffix is added to the account name", 0, 560, 236, 180, 34, 1151);
            Ctl("Edit", "", WS_TABSTOP | 0x80 /* ES_AUTOHSCROLL */, 445, 238, 105, 22, 1152);
            // ---- controls for findings_062.py (right of / below the old ones)
            react = Ctl("Static", "react", 0, 10, 372, 700, 18, 1190);
            codesStatic = Ctl("Static", "", 0, 10, 392, 700, 18, 1191);   // notification codes of list view #1600 (diagnostics)
            var d1 = Ctl("SysDateTimePick32", "", WS_TABSTOP | 0x0 /* DTS_SHORTDATEFORMAT */, 740, 10, 140, 24, 1300);
            var d2 = Ctl("SysDateTimePick32", "", WS_TABSTOP | 0x9 /* DTS_TIMEFORMAT */, 885, 10, 120, 24, 1301);
            var stp = Marshal.AllocHGlobal(16);
            Marshal.WriteInt16(stp, 0, 2026); Marshal.WriteInt16(stp, 2, 1); Marshal.WriteInt16(stp, 4, 4); Marshal.WriteInt16(stp, 6, 15);
            Marshal.WriteInt16(stp, 8, 10); Marshal.WriteInt16(stp, 10, 0); Marshal.WriteInt16(stp, 12, 0); Marshal.WriteInt16(stp, 14, 0);
            SendMessageW(d1, 0x1002 /* DTM_SETSYSTEMTIME */, IntPtr.Zero, stp);
            SendMessageW(d2, 0x1002, IntPtr.Zero, stp);
            Marshal.FreeHGlobal(stp);
            tab = Ctl("SysTabControl32", "", WS_TABSTOP, 740, 50, 270, 60, 1400);
            for (int i = 0; i < tabNames.Length; i++)
            {
                var ti = new TCITEM { mask = 0x1 /* TCIF_TEXT */, pszText = Marshal.StringToHGlobalUni(tabNames[i]) };
                SendMessageW(tab, 0x133E /* TCM_INSERTITEMW */, (IntPtr)i, ref ti);
            }
            var ce = Ctl("ComboBox", "", WS_VSCROLL | WS_TABSTOP | 0x2 /* CBS_DROPDOWN */ | 0x40 /* CBS_AUTOHSCROLL */, 740, 130, 180, 200, 1500);
            foreach (var s in new[] { "1 All", "10 testint", "11 XBC_Test" }) SendMessageW(ce, 0x0143, IntPtr.Zero, s);
            var cm = Ctl("ComboBox", "", WS_VSCROLL | WS_TABSTOP | 0x3 /* CBS_DROPDOWNLIST */, 930, 130, 70, 300, 1501);
            for (int i = 0; i < 60; i++) SendMessageW(cm, 0x0143, IntPtr.Zero, i.ToString("D2"));
            var cs = Ctl("ComboBox", "", WS_VSCROLL | WS_TABSTOP | 0x3 /* CBS_DROPDOWNLIST */, 10, 420, 140, 150, 1502);
            foreach (var s in new[] { "None", "Trigger" }) SendMessageW(cs, 0x0143, IntPtr.Zero, s);
            SendMessageW(cs, 0x014E, (IntPtr)0, IntPtr.Zero);
            editSelEndOk = Ctl("Edit", "", WS_TABSTOP | 0x08000000 /* WS_DISABLED */ | 0x80, 160, 420, 120, 22, 1503);
            Ctl("Edit", "fixed", WS_TABSTOP | 0x800 /* ES_READONLY */ | 0x80, 290, 420, 100, 22, 1504);
            List(1600, 740, 170, 260, 150, new[] { "B1", "B2", "B3", "B4", "B5" });
            var lb = Ctl("ListBox", "", WS_BORDER | WS_VSCROLL | WS_TABSTOP | 0x1 /* LBS_NOTIFY */, 740, 330, 120, 200, 1700);
            for (int i = 1; i <= 2000; i++) SendMessageW(lb, 0x0180 /* LB_ADDSTRING */, IntPtr.Zero, i.ToString("D4"));
            Ctl("Button", "Start", WS_TABSTOP, 880, 330, 110, 26, 1800);
            btnDelayed = Ctl("Button", "Delayed OK", WS_TABSTOP | 0x08000000 /* WS_DISABLED */, 880, 364, 110, 26, 1801);
            Ctl("Button", "Late window", WS_TABSTOP, 880, 398, 110, 26, 1802);
            Ctl("Button", "Copy", WS_TABSTOP, 880, 432, 110, 26, 1803);
            Ctl("Button", "Busy", WS_TABSTOP, 880, 466, 110, 26, 1804);
            LoadLibraryW("Msftedit.dll");
            var re = Ctl("RICHEDIT50W", "", WS_BORDER | WS_TABSTOP | 0x4 /* ES_MULTILINE */ | 0x40 /* ES_AUTOVSCROLL */, 880, 500, 110, 50, 1805);
            SendMessageW(re, 0x0445 /* EM_SETEVENTMASK */, IntPtr.Zero, (IntPtr)1 /* ENM_CHANGE */);
        }
        else Ctl("Static", "Configurator child process", 0, 10, 10, 300, 18, 100);
        MSG msg;
        while (GetMessageW(out msg, IntPtr.Zero, 0, 0) > 0) { TranslateMessage(ref msg); DispatchMessageW(ref msg); }
    }
}
'@
Add-Type -TypeDefinition $src -Language CSharp -IgnoreWarnings
[KraftTestWindow]::Run($PSCommandPath, [bool]$Child, [bool]$Late)

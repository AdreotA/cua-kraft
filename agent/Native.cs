using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Kraft;

/// Win32 calls. Everything here works without mouse and without focus changes.
static partial class Native
{
    public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern bool IsHungAppWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);
    [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint msg, IntPtr w, IntPtr l, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    public static extern IntPtr SendMessageTimeoutText(IntPtr hwnd, uint msg, IntPtr w, string l, uint flags, uint timeoutMs, out IntPtr result);
    [DllImport("user32.dll")] public static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern IntPtr GetDlgItem(IntPtr dlg, int id);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int idx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageTimeoutW")]
    static extern IntPtr SendMessageTimeoutSb(IntPtr hwnd, uint msg, IntPtr w, StringBuilder l, uint flags, uint timeoutMs, out IntPtr result);

    /// Text of a foreign control (the system marshals WM_GETTEXT across processes)
    public static string GetText(IntPtr h, int max = 4096) => TryGetText(h, max, 2000) ?? "";

    /// Null: no answer within ms, or at once from a window Windows already counts as hung.
    public static string TryGetText(IntPtr h, int max, uint ms)
    {
        var sb = new StringBuilder(max);
        return SendMessageTimeoutSb(h, 0x000D, (IntPtr)max, sb, SMTO_ABORTIFHUNG, ms, out _) == IntPtr.Zero ? null : sb.ToString();
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string sddl, uint rev, out IntPtr sd, out uint size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);
    [StructLayout(LayoutKind.Sequential)]
    struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateNamedPipe(string name, uint openMode, uint pipeMode, uint maxInst, uint outBuf, uint inBuf, uint timeout, ref SECURITY_ATTRIBUTES sa);

    /// Pipe only for the own user AND high integrity level (No-Write-Up/No-Read-Up for medium processes),
    /// remote access via SMB rejected. SSH logons as admin run at high integrity and get through.
    public static Microsoft.Win32.SafeHandles.SafePipeHandle CreateSecurePipe(string name, string userSid, bool first)
    {
        var sddl = "D:P(A;;GA;;;" + userSid + ")S:(ML;;NWNR;;;HI)";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, 1, out var sd, out _))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            var sa = new SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<SECURITY_ATTRIBUTES>(), lpSecurityDescriptor = sd };
            // PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED ; PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS
            // first instance with FILE_FLAG_FIRST_PIPE_INSTANCE: if another program has taken the name first, this fails
            // instead of silently creating another instance under a foreign security descriptor.
            var h = CreateNamedPipe(@"\\.\pipe\" + name, 0x3 | 0x40000000 | (first ? 0x00080000u : 0u), 0x8, 8, 65536, 65536, 0, ref sa);
            if (h == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception();
            return new Microsoft.Win32.SafeHandles.SafePipeHandle(h, true);
        }
        finally { LocalFree(sd); }
    }

    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(IntPtr pipe, out uint pid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr proc, uint access, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int ret);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
    [DllImport("advapi32.dll")] static extern IntPtr GetSidSubAuthority(IntPtr sid, uint idx);

    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int n);
    [DllImport("kernel32.dll")] static extern bool SetHandleInformation(IntPtr h, uint mask, uint flags);

    /// Clears HANDLE_FLAG_INHERIT on stdin, stdout and stderr, so that started programs do not hold them open.
    public static void StdHandlesNotInheritable()
    {
        foreach (var n in new[] { -10, -11, -12 })
        {
            var h = GetStdHandle(n);
            if (h != IntPtr.Zero && h != new IntPtr(-1)) SetHandleInformation(h, 1 /* HANDLE_FLAG_INHERIT */, 0);
        }
    }

    /// Integrity level of a process (0x3000 = high), -1 if it cannot be opened, DecideWins.TokenUnreadable if its token
    /// cannot be read
    public static int Integrity(int pid)
    {
        var p = OpenProcess(0x1000, false, pid);
        if (p == IntPtr.Zero) return -1;
        try
        {
            if (!OpenProcessToken(p, 0x0008, out var tok)) return DecideWins.TokenUnreadable;
            try
            {
                GetTokenInformation(tok, 25 /* TokenIntegrityLevel */, IntPtr.Zero, 0, out int len);
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(tok, 25, buf, len, out _)) return -1;
                    var sid = Marshal.ReadIntPtr(buf);
                    int n = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, (uint)(n - 1)));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(p); }
    }

    public static string ProcPath(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return null;
        try { var sb = new StringBuilder(1024); int n = sb.Capacity; return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null; }
        finally { CloseHandle(h); }
    }

    [DllImport("advapi32.dll")] static extern uint GetSecurityInfo(IntPtr h, int type, uint info, IntPtr o, IntPtr g, IntPtr d, IntPtr s, out IntPtr sd);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)] static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(IntPtr sd, uint rev, uint info, out IntPtr str, IntPtr len);

    /// Integrity label of the pipe itself (SDDL of the SACL part). A non-elevated process cannot set an HI label.
    public static string PipeLabel(IntPtr pipe)
    {
        if (GetSecurityInfo(pipe, 6 /* SE_KERNEL_OBJECT */, 0x10 /* LABEL */, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, out var sd) != 0) return null;
        try { return ConvertSecurityDescriptorToStringSecurityDescriptor(sd, 1, 0x10, out var str, IntPtr.Zero) ? Marshal.PtrToStringUni(str) : null; }
        finally { LocalFree(sd); }
    }

    /// Bridge: is the pipe server our agent (kraftw.exe/kraft.exe from the same folder) at high integrity level,
    /// and does the pipe itself carry the HI label? (protection against a pipe squatted beforehand)
    public static string CheckPipeServer(IntPtr pipe)
    {
        var label = PipeLabel(pipe) ?? "";
        if (!label.Contains("NWNR;;;HI")) return "Pipe does not carry integrity label HI (" + label + ")";
        if (!GetNamedPipeServerProcessId(pipe, out var pid)) return "Server pid unknown";
        var path = ProcPath((int)pid);
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        bool ok = path != null && string.Equals(Path.GetDirectoryName(path), dir, StringComparison.OrdinalIgnoreCase)
                  && (Path.GetFileName(path).Equals("kraftw.exe", StringComparison.OrdinalIgnoreCase)
                      || Path.GetFileName(path).Equals("kraft.exe", StringComparison.OrdinalIgnoreCase));
        if (!ok) return "Pipe server is not kraftw.exe from " + dir + " (pid " + pid + ", " + (path ?? "?") + ")";
        int il = Integrity((int)pid);
        if (il < 0x3000) return "Pipe server is not running elevated (integrity 0x" + il.ToString("X") + ")";
        return null;
    }

    /// Account (SID) a process runs under, null on error
    public static string ProcessUser(int pid)
    {
        var p = OpenProcess(0x1000, false, pid);
        if (p == IntPtr.Zero) return null;
        try
        {
            if (!OpenProcessToken(p, 0x0008, out var tok)) return null;
            try
            {
                GetTokenInformation(tok, 1 /* TokenUser */, IntPtr.Zero, 0, out int len);
                if (len <= 0) return null;
                var buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(tok, 1, buf, len, out _)) return null;
                    return new System.Security.Principal.SecurityIdentifier(Marshal.ReadIntPtr(buf)).Value;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(tok); }
        }
        finally { CloseHandle(p); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WINTRUST_FILE_INFO { public int cbStruct; public string pcwszFilePath; public IntPtr hFile, pgKnownSubject; }

    [StructLayout(LayoutKind.Sequential)]
    struct WINTRUST_DATA
    {
        public int cbStruct; public IntPtr pPolicyCallbackData, pSIPClientData;
        public uint dwUIChoice, fdwRevocationChecks, dwUnionChoice; public IntPtr pFile;
        public uint dwStateAction; public IntPtr hWVTStateData, pwszURLReference;
        public uint dwProvFlags, dwUIContext; public IntPtr pSignatureSettings;
    }

    [DllImport("wintrust.dll", CharSet = CharSet.Unicode)] static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);
    static readonly Dictionary<string, Decide.Signature> sigCache = new(StringComparer.OrdinalIgnoreCase);

    /// Authenticode signature of a file (WinVerifyTrust, no revocation check over the network, cached per file version)
    public static Decide.Signature FileSignature(string path)
    {
        string key;
        try { var fi = new FileInfo(path); key = path + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks; }
        catch (Exception) { return Decide.Signature.Unknown; }
        lock (sigCache) if (sigCache.TryGetValue(key, out var c)) return c;
        var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");   // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = path };
        var pf = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pf, false);
            var d = new WINTRUST_DATA
            {
                cbStruct = Marshal.SizeOf<WINTRUST_DATA>(), dwUIChoice = 2 /* WTD_UI_NONE */, fdwRevocationChecks = 0,
                dwUnionChoice = 1 /* WTD_CHOICE_FILE */, pFile = pf, dwStateAction = 0,
                dwProvFlags = 0x10 | 0x1000 /* WTD_REVOCATION_CHECK_NONE | WTD_CACHE_ONLY_URL_RETRIEVAL */,
            };
            int r = WinVerifyTrust(new IntPtr(-1) /* INVALID_HANDLE_VALUE: no UI */, ref action, ref d);
            var sig = r == 0 ? Decide.Signature.Valid
                : (uint)r == 0x800B0100 /* TRUST_E_NOSIGNATURE */ ? Decide.Signature.Unsigned : Decide.Signature.Invalid;
            lock (sigCache) sigCache[key] = sig;
            return sig;
        }
        finally { Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pf); Marshal.FreeHGlobal(pf); }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
    [StructLayout(LayoutKind.Sequential)]
    struct BY_HANDLE_FILE_INFORMATION
    {
        // FILETIME is two DWORDs (4-byte aligned): a long here would shift every later field by 4 bytes
        public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetFileInformationByHandle(IntPtr h, out BY_HANDLE_FILE_INFORMATION info);

    /// Volume serial and file index of a file (links and junctions on the way resolved), null on error
    static (uint, uint, uint)? FileId(string path)
    {
        // FILE_READ_ATTRIBUTES, share read/write/delete, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS
        var h = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (h == new IntPtr(-1)) return null;
        try { return GetFileInformationByHandle(h, out var i) ? (i.VolumeSerial, i.IndexHigh, i.IndexLow) : null; }
        finally { CloseHandle(h); }
    }

    /// Are both paths the same file? (the cua-driver installer links bin to a versioned folder: text comparison fails)
    public static bool SameFile(string a, string b)
    {
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
        var x = FileId(a);
        return x != null && x.Equals(FileId(b));
    }

    /// Passthrough: is the pipe served by the expected cua-driver.exe (full path, config.json upstream_path), elevated,
    /// under the agent's own account, with a valid signature? (Otherwise another program that takes the pipe before
    /// the daemon, or a renamed copy elsewhere, would receive the elevated agent's calls including secrets.)
    public static string CheckUpstreamServer(IntPtr pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe, out var pid)) return "Server pid of the cua-driver pipe unknown";
        var path = ProcPath((int)pid);
        string expected;
        try { expected = Path.GetFullPath(Config.UpstreamPathOrDefault); } catch (Exception) { expected = null; }
        bool same = path != null && expected != null && SameFile(path, expected);
        string me;
        using (var id = System.Security.Principal.WindowsIdentity.GetCurrent()) me = id.User?.Value;
        var bad = Decide.UpstreamServer(path, expected, same, ProcessUser((int)pid), me, Integrity((int)pid),
            same ? FileSignature(path) : Decide.Signature.Unknown, Config.UpstreamAllowUnsigned,
            OwnIntegrity() is int own && own > 0 && own < 0x3000 ? own : 0x3000);
        return bad == null ? null : bad + " (pid " + pid + ")";
    }

    [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int val, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] public static extern int DwmGetWindowRect(IntPtr hwnd, int attr, out RECT val, int size);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }
    [DllImport("user32.dll")] public static extern bool PhysicalToLogicalPointForPerMonitorDPI(IntPtr hwnd, ref POINT pt);
    [DllImport("user32.dll")] public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr mon, int type, out uint x, out uint y);
    [DllImport("user32.dll")] public static extern IntPtr GetWindowDpiAwarenessContext(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int GetAwarenessFromDpiAwarenessContext(IntPtr ctx);

    public static uint MonitorDpi(IntPtr hwnd)
    {
        var m = MonitorFromWindow(hwnd, 2);
        return GetDpiForMonitor(m, 0, out var x, out _) == 0 ? x : 96;
    }

    /// 0 unaware, 1 system, 2 per monitor
    public static int Awareness(IntPtr hwnd) => GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(hwnd));

    /// lParam for mouse-style messages with a screen point (physical pixels -> target window coordinates)
    public static IntPtr ScreenLParam(IntPtr hwnd, int x, int y)
    {
        var pt = new POINT { X = x, Y = y };
        PhysicalToLogicalPointForPerMonitorDPI(hwnd, ref pt);
        return (IntPtr)(((pt.Y & 0xFFFF) << 16) | (pt.X & 0xFFFF));
    }

    public const uint GW_OWNER = 4;
    public const uint GA_PARENT = 1;
    public const uint WM_NULL = 0x0000, WM_CLOSE = 0x0010, WM_SETTEXT = 0x000C, WM_CONTEXTMENU = 0x007B,
        WM_CANCELMODE = 0x001F, WM_COMMAND = 0x0111, BM_CLICK = 0x00F5, PSM_SETCURSEL = 0x0400 + 101, TCM_GETCURSEL = 0x1300 + 11,
        TVM_SELECTITEM = 0x1100 + 11, TVM_GETNEXTITEM = 0x1100 + 10, TVM_MAPACCIDTOHTREEITEM = 0x1100 + 42;
    public const uint SMTO_BLOCK = 0x1, SMTO_ABORTIFHUNG = 0x2;

    public static string Text(IntPtr h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string Class(IntPtr h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static int Pid(IntPtr h)
    {
        GetWindowThreadProcessId(h, out var pid);
        return (int)pid;
    }

    public static bool Cloaked(IntPtr h) => DwmGetWindowAttribute(h, 14, out var v, 4) == 0 && v != 0;

    /// Does the window respond within ms? (protection against UIA calls into a hung program)
    public static bool Responsive(IntPtr h, uint ms = 1000)
    {
        if (IsHungAppWindow(h)) return false;
        return SendMessageTimeout(h, WM_NULL, IntPtr.Zero, IntPtr.Zero, SMTO_ABORTIFHUNG | SMTO_BLOCK, ms, out _) != IntPtr.Zero;
    }

    [DllImport("kernel32.dll")] static extern IntPtr VirtualAllocEx(IntPtr p, IntPtr addr, UIntPtr size, uint type, uint protect);
    [DllImport("kernel32.dll")] static extern bool VirtualFreeEx(IntPtr p, IntPtr addr, UIntPtr size, uint type);
    [DllImport("kernel32.dll")] static extern bool WriteProcessMemory(IntPtr p, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr written);
    public const uint LVM_SETITEMSTATE = 0x1000 + 43, LVM_GETITEMSTATE = 0x1000 + 44, LVM_ENSUREVISIBLE = 0x1000 + 19;

    [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr p, IntPtr addr, byte[] buf, UIntPtr size, out UIntPtr read);
    [DllImport("kernel32.dll")] static extern bool IsWow64Process(IntPtr p, out bool wow);
    [DllImport("user32.dll")] public static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);
    public delegate bool EnumChildProc(IntPtr hwnd, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr l);
    public const uint LVM_GETITEMCOUNT = 0x1004, LVM_GETITEMRECT = 0x100E, LVM_GETHEADER = 0x101F, LVM_GETITEMTEXTW = 0x1073, HDM_GETITEMCOUNT = 0x1200;

    /// Whether a child window of parent belongs to another process (UWP frame host, WebView2, embedded programs).
    public static bool HasForeignChild(IntPtr parent, int pid)
    {
        bool found = false;
        EnumChildWindows(parent, (h, _) => { if (Pid(h) != pid) { found = true; return false; } return true; }, IntPtr.Zero);
        return found;
    }

    public static List<IntPtr> Children(IntPtr parent)
    {
        var l = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) => { l.Add(h); return true; }, IntPtr.Zero);
        return l;
    }

    public static List<IntPtr> ChildrenOfClass(IntPtr parent, string cls) => ChildrenOfClass(parent, c => c == cls);

    public static List<IntPtr> ChildrenOfClass(IntPtr parent, Func<string, bool> cls)
    {
        var l = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) => { if (IsWindowVisible(h) && cls(Class(h))) l.Add(h); return true; }, IntPtr.Zero);
        return l;
    }

    /// Visible descendant child HWNDs with the given Win32 dialog control ID (used for fast numeric-aid lookup).
    public static List<IntPtr> ChildrenWithCtrlId(IntPtr parent, int ctlId)
    {
        var l = new List<IntPtr>();
        EnumChildWindows(parent, (h, _) => { if (IsWindowVisible(h) && GetDlgCtrlID(h) == ctlId) l.Add(h); return true; }, IntPtr.Zero);
        return l;
    }

    /// Bulk lookup of visible descendant child HWNDs for multiple Win32 dialog control IDs in one EnumChildWindows pass.
    public static Dictionary<int, List<IntPtr>> ChildrenByCtrlIds(IntPtr parent, HashSet<int> wantIds)
    {
        var map = new Dictionary<int, List<IntPtr>>();
        if (wantIds.Count == 0) return map;
        EnumChildWindows(parent, (h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            int id = GetDlgCtrlID(h);
            if (!wantIds.Contains(id)) return true;
            if (!map.TryGetValue(id, out var l)) map[id] = l = new();
            l.Add(h);
            return true;
        }, IntPtr.Zero);
        return map;
    }

    /// Columns of a list view (1 without a header: list, icon view).
    public static int ListViewColumns(IntPtr lv)
    {
        var hdr = Send(lv, LVM_GETHEADER, 0, 0, 2000);
        return hdr == IntPtr.Zero ? 1 : Math.Max(1, (int)(long)Send(hdr, HDM_GETITEMCOUNT, 0, 0, 2000));
    }

    /// Rows of a foreign SysListView32 via LVM_GETITEMTEXTW: LVITEM + text buffer in the target process.
    /// For lists whose items the UIA proxy does not return (MMC on Server 2022, measured 2026-10-29) and for the fast
    /// row lookup by name. 64-bit and 32-bit (WOW64) target processes: the LVITEMW layout differs from pszText on.
    /// cols: number of columns to read (default all, at most maxCols). total is -1 if the list did not answer in time.
    /// states: filled per row with the state image index (0 none, 1 unchecked, 2 checked: lists with check boxes).
    /// budgetMs: stop after this time (0 = no limit), also within a row; the complete rows read so far are returned.
    public static List<string[]> ListViewRows(IntPtr lv, int start, int max, out int total, int cols = 0,
        List<int> states = null, long budgetMs = 0, int maxCols = 8)
    {
        long t0 = Environment.TickCount64;
        // total -1: the list did not answer in time (not the same as an empty list)
        total = TrySend(lv, LVM_GETITEMCOUNT, 0, 0, 2000, out var cnt) ? (int)(long)cnt : -1;
        var rows = new List<string[]>();
        if (total <= 0) return rows;
        if (cols <= 0) cols = Math.Min(ListViewColumns(lv), Math.Max(1, maxCols));
        var proc = OpenProcess(0x0008 | 0x0020 | 0x0010 | 0x0400, false, Pid(lv));
        if (proc == IntPtr.Zero) return rows;
        try
        {
            bool wow = IsWow64Process(proc, out var w32) && w32;
            var (pText, pMax) = Decide.LvItemTextOffsets(wow);
            const int TXT = 512;
            // One LVITEM per column, all written with one call per row: LVM_GETITEMTEXT takes the row from wParam, but
            // the control may write into the structure (it is allowed to point pszText at its own text), so the
            // structures are fresh for every row. A row costs one write, and one message and one read per cell.
            const int ITEM = 96;
            int textAt = cols * ITEM;
            var mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)(textAt + TXT * 2), 0x3000, 0x04);
            if (mem == IntPtr.Zero) return rows;
            if (wow && (ulong)(long)mem > uint.MaxValue) { VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000); return rows; }
            var items = new byte[textAt];
            for (int c = 0; c < cols; c++)
            {
                int o = c * ITEM;
                BitConverter.GetBytes(c).CopyTo(items, o + 8);                                   // iSubItem
                if (wow) BitConverter.GetBytes((uint)((long)mem + textAt)).CopyTo(items, o + pText);   // pszText (32-bit pointer)
                else BitConverter.GetBytes((long)mem + textAt).CopyTo(items, o + pText);
                BitConverter.GetBytes(TXT).CopyTo(items, o + pMax);                              // cchTextMax
            }
            bool ok = true;
            bool over() => budgetMs > 0 && Environment.TickCount64 - t0 >= budgetMs;
            var tb = new byte[TXT * 2];
            for (int i = start; i < Math.Min(total, start + max) && ok && !over(); i++)
            {
                if (!WriteProcessMemory(proc, mem, items, (UIntPtr)items.Length, out _)) break;
                var row = new string[cols];
                for (int c = 0; c < cols; c++)
                {
                    if (c > 0 && over()) { ok = false; break; }
                    if (SendMessageTimeout(lv, LVM_GETITEMTEXTW, (IntPtr)i, mem + c * ITEM, SMTO_ABORTIFHUNG, 2000, out var n) == IntPtr.Zero) { ok = false; mem = IntPtr.Zero; break; }
                    int len = Math.Clamp((int)(long)n, 0, TXT - 1);
                    if (len > 0 && !ReadProcessMemory(proc, mem + textAt, tb, (UIntPtr)(len * 2), out _)) len = 0;
                    row[c] = Encoding.Unicode.GetString(tb, 0, len * 2);
                }
                if (!ok) break;
                if (states != null)
                {
                    if (SendMessageTimeout(lv, LVM_GETITEMSTATE, (IntPtr)i, (IntPtr)LVIS_STATEIMAGEMASK, SMTO_ABORTIFHUNG, 2000, out var st) == IntPtr.Zero) { ok = false; mem = IntPtr.Zero; break; }
                    states.Add((int)(((long)st & LVIS_STATEIMAGEMASK) >> 12));
                }
                rows.Add(row);
            }
            // On timeout (mem = 0) do not free: the message could still read the buffer
            if (mem != IntPtr.Zero) VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000);
        }
        finally { CloseHandle(proc); }
        return rows;
    }


    public const uint LVM_GETNEXTITEM = 0x1000 + 12, LVM_GETSELECTIONMARK = 0x1000 + 66, LVM_SETSELECTIONMARK = 0x1000 + 67;
    public const int LVIS_STATEIMAGEMASK = 0xF000;

    /// Indices of the selected rows of a SysListView32 (LVM_GETNEXTITEM with LVNI_SELECTED, no buffer needed).
    public static List<int> ListViewSelected(IntPtr lv, int max = 20)
    {
        var l = new List<int>();
        long i = -1;
        while (l.Count < max)
        {
            var r = SendMessageTimeout(lv, LVM_GETNEXTITEM, (IntPtr)i, (IntPtr)0x2 /* LVNI_SELECTED */, SMTO_ABORTIFHUNG, 1000, out var n);
            if (r == IntPtr.Zero) break;
            long idx = (int)(long)n;
            if (idx < 0 || idx == i) break;
            l.Add((int)idx);
            i = idx;
        }
        return l;
    }

    // ------------------------------------------------------------ Win32 combo box (the system marshals these string messages)

    public const uint CB_GETCOUNT = 0x0146, CB_GETCURSEL = 0x0147, CB_GETLBTEXT = 0x0148, CB_GETLBTEXTLEN = 0x0149,
        CB_SETCURSEL = 0x014E, CB_SHOWDROPDOWN = 0x014F, CB_FINDSTRINGEXACT = 0x0158, CB_GETDROPPEDSTATE = 0x0157;
    public const int CBN_SELCHANGE = 1, CBN_CLOSEUP = 8, CBN_SELENDOK = 9, CBS_DROPDOWNLIST = 3;

    public static int ComboCount(IntPtr cb) => (int)(long)Send(cb, CB_GETCOUNT, 0, 0, 2000);
    public static int ComboCurSel(IntPtr cb) => (int)(long)Send(cb, CB_GETCURSEL, 0, 0, 2000);

    public static string ComboItem(IntPtr cb, int i)
    {
        int len = (int)(long)Send(cb, CB_GETLBTEXTLEN, i, 0, 2000);
        if (len < 0 || len > 4096) return null;
        var sb = new StringBuilder(len + 2);
        if (SendMessageTimeoutSb(cb, CB_GETLBTEXT, (IntPtr)i, sb, SMTO_ABORTIFHUNG, 2000, out var n) == IntPtr.Zero || (long)n < 0) return null;
        return sb.ToString();
    }

    public static int ComboFindExact(IntPtr cb, string text)
    {
        if (SendMessageTimeoutText(cb, CB_FINDSTRINGEXACT, (IntPtr)(-1), text, SMTO_ABORTIFHUNG, 2000, out var r) == IntPtr.Zero) return -1;
        return (int)(long)r;
    }

    /// Style CBS_DROPDOWNLIST: selection list without edit part (choose only, no free text).
    public static bool IsDropDownList(IntPtr cb) => ((long)GetWindowLongPtr(cb, -16) & 3) == CBS_DROPDOWNLIST;

    [StructLayout(LayoutKind.Sequential)]
    struct COMBOBOXINFO { public int cbSize; public RECT rcItem, rcButton; public int stateButton; public IntPtr hwndCombo, hwndItem, hwndList; }
    [DllImport("user32.dll")] static extern bool GetComboBoxInfo(IntPtr hwnd, ref COMBOBOXINFO info);

    /// Drop-down list window (class ComboLBox) of a combo box; it is a separate top-level window while open.
    public static IntPtr ComboList(IntPtr cb)
    {
        var i = new COMBOBOXINFO { cbSize = Marshal.SizeOf<COMBOBOXINFO>() };
        return GetComboBoxInfo(cb, ref i) ? i.hwndList : IntPtr.Zero;
    }

    // ------------------------------------------------------------ processes

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID; public IntPtr th32DefaultHeapID; public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase; public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }
    [DllImport("kernel32.dll")] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);

    /// Processes whose parent is the given process (one snapshot): programs a menu command or button started.
    public static List<(int pid, string exe)> ChildProcesses(int parent)
    {
        var l = new List<(int, string)>();
        var snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == (IntPtr)(-1)) return l;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                if ((int)e.th32ParentProcessID == parent && (int)e.th32ProcessID != parent) l.Add(((int)e.th32ProcessID, e.szExeFile));
        }
        finally { CloseHandle(snap); }
        return l;
    }

    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr h, int cls, out IntPtr value, int size, out int ret);
    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);

    /// Console host process (conhost.exe / OpenConsole.exe) of a process, 0 if none or not readable
    /// (ProcessConsoleHostProcess = 49; the low two bits are flags).
    public static int ConsoleHost(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == IntPtr.Zero) return 0;
        try { return NtQueryInformationProcess(h, 49, out var v, IntPtr.Size, out _) == 0 ? (int)(v.ToInt64() & ~3L) : 0; }
        finally { CloseHandle(h); }
    }

    /// Console programs in the session of the given process whose console host is conhost/OpenConsole (candidates for a
    /// Windows Terminal window: a program started elsewhere is handed to the terminal by its conhost, it is no child of
    /// WindowsTerminal.exe). Hosts, terminals and shells' own helper processes excluded.
    public static List<(int pid, string exe)> ConsoleClientsInSession(int anyPidOfSession)
    {
        var l = new List<(int, string)>();
        if (!ProcessIdToSessionId(anyPidOfSession, out var sess)) return l;
        var all = new List<(int pid, string exe)>();
        var snap = CreateToolhelp32Snapshot(0x2, 0);
        if (snap == IntPtr.Zero || snap == (IntPtr)(-1)) return l;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e)) all.Add(((int)e.th32ProcessID, e.szExeFile));
        }
        finally { CloseHandle(snap); }
        var names = all.ToDictionary(x => x.pid, x => x.exe);
        foreach (var (pid, exe) in all)
        {
            if (Decide.IsConsoleHostProcess(exe) || exe.Equals("WindowsTerminal.exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (!ProcessIdToSessionId(pid, out var s) || s != sess) continue;
            int host = ConsoleHost(pid);
            if (host > 0 && names.TryGetValue(host, out var hn) && Decide.IsConsoleHostProcess(hn)) l.Add((pid, exe));
        }
        return l;
    }

    /// Parent process IDs of the given processes (reuses the short-lived process snapshot). Used to attribute windows of
    /// a program that another program started (menu command "Configure ..." starts a separate EXE).
    public static Dictionary<int, int> ParentPids(IEnumerable<int> pids)
    {
        var want = pids.ToHashSet();
        var d = new Dictionary<int, int>();
        if (want.Count == 0) return d;
        var map = ProcessSnapshotFor(want);
        foreach (var pid in want)
            if (map.TryGetValue(pid, out var info)) d[pid] = info.parent;
        return d;
    }

    /// Parent, grandparent, ... (up to maxDepth) of a process from the short-lived process snapshot, with cycle guard.
    public static List<(int pid, string exe)> AncestorChain(int pid, int maxDepth = 4)
    {
        var chain = new List<(int, string)>();
        if (pid <= 0 || maxDepth <= 0) return chain;
        var map = ProcessSnapshotFor(pid);
        var seen = new HashSet<int> { pid };
        int cur = pid;
        for (int i = 0; i < maxDepth && map.TryGetValue(cur, out var info); i++)
        {
            int ppid = info.parent;
            if (ppid <= 0 || !seen.Add(ppid) || !map.TryGetValue(ppid, out var pinfo)) break;
            chain.Add((ppid, pinfo.exe));
            cur = ppid;
        }
        return chain;
    }

    /// Screen center (indented from the left) of a row of a foreign SysListView32
    public static POINT? ListViewItemPoint(IntPtr lv, int idx)
    {
        var proc = OpenProcess(0x0008 | 0x0020 | 0x0010 | 0x0400, false, Pid(lv));
        if (proc == IntPtr.Zero) return null;
        try
        {
            var mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)16, 0x3000, 0x04);
            if (mem == IntPtr.Zero) return null;
            var b = new byte[16];   // left = LVIR_BOUNDS (0)
            WriteProcessMemory(proc, mem, b, (UIntPtr)16, out _);
            if (SendMessageTimeout(lv, LVM_GETITEMRECT, (IntPtr)idx, mem, SMTO_ABORTIFHUNG, 2000, out var r) == IntPtr.Zero || r == IntPtr.Zero) return null;
            ReadProcessMemory(proc, mem, b, (UIntPtr)16, out _);
            VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000);
            int l = BitConverter.ToInt32(b, 0), t = BitConverter.ToInt32(b, 4), rr = BitConverter.ToInt32(b, 8), bo = BitConverter.ToInt32(b, 12);
            var pt = new POINT { X = l + Math.Min((rr - l) / 2, 40), Y = (t + bo) / 2 };
            ClientToScreen(lv, ref pt);
            return pt;
        }
        finally { CloseHandle(proc); }
    }

    /// LVM_SETITEMSTATE needs an LVITEM in the target process: allocate 96 bytes, write state/stateMask, send, free.
    /// (mask, iItem, iSubItem, state, stateMask have the same layout in 32- and 64-bit: offsets 0..19)
    public static bool ListViewSetState(IntPtr lv, int index, uint state, uint mask)
    {
        var proc = OpenProcess(0x0008 | 0x0020 | 0x0010 | 0x0400, false, Pid(lv));   // VM_OPERATION|VM_WRITE|VM_READ|QUERY_INFORMATION
        if (proc == IntPtr.Zero) return false;
        try
        {
            var mem = VirtualAllocEx(proc, IntPtr.Zero, (UIntPtr)96, 0x3000, 0x04);
            if (mem == IntPtr.Zero) return false;
            try
            {
                var b = new byte[96];
                BitConverter.GetBytes(state).CopyTo(b, 12);
                BitConverter.GetBytes(mask).CopyTo(b, 16);
                if (!WriteProcessMemory(proc, mem, b, (UIntPtr)96, out _)) { VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000); return false; }
                if (SendMessageTimeout(lv, LVM_SETITEMSTATE, (IntPtr)index, mem, SMTO_ABORTIFHUNG, 3000, out _) == IntPtr.Zero)
                {
                    // Timeout: the message may still be delivered and will then read this memory.
                    // So do not free it (deliberately leak the 96 bytes).
                    return false;
                }
                VirtualFreeEx(proc, mem, UIntPtr.Zero, 0x8000);
                return true;
            }
            catch { return false; }
        }
        finally { CloseHandle(proc); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MENUITEMINFO
    {
        public uint cbSize, fMask, fType, fState, wID;
        public IntPtr hSubMenu, hbmpChecked, hbmpUnchecked, dwItemData;
        public IntPtr dwTypeData;
        public uint cch;
        public IntPtr hbmpItem;
    }
    [DllImport("user32.dll")] static extern int GetMenuItemCount(IntPtr hmenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMenuItemInfo(IntPtr hmenu, uint item, bool byPos, ref MENUITEMINFO mii);
    public const uint MN_GETHMENU = 0x01E1, MN_SELECTITEM = 0x01E5;

    public record MenuEntry(int Pos, string Text, bool Disabled, bool Sub, bool Separator, uint Id);

    /// Items of an open Win32 popup menu (#32768) via its HMENU (works across processes).
    public static List<MenuEntry> MenuEntries(IntPtr popup)
    {
        var res = new List<MenuEntry>();
        var hm = Send(popup, MN_GETHMENU, 0, 0, 1000);
        if (hm == IntPtr.Zero) return null;
        int n = GetMenuItemCount(hm);
        for (int i = 0; i < n; i++)
        {
            var mii = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(), fMask = 0x1 | 0x2 | 0x4 | 0x40 | 0x100 };   // STATE|ID|SUBMENU|STRING|FTYPE
            if (!GetMenuItemInfo(hm, (uint)i, true, ref mii)) continue;
            string text = "";
            if (mii.cch > 0)
            {
                var buf = Marshal.AllocHGlobal((int)(mii.cch + 1) * 2);
                try
                {
                    mii.dwTypeData = buf;
                    mii.cch += 1;
                    mii.fMask = 0x40;
                    if (GetMenuItemInfo(hm, (uint)i, true, ref mii)) text = Marshal.PtrToStringUni(buf) ?? "";
                }
                finally { Marshal.FreeHGlobal(buf); }
                mii.fMask = 0;
            }
            var fresh = new MENUITEMINFO { cbSize = (uint)Marshal.SizeOf<MENUITEMINFO>(), fMask = 0x1 | 0x2 | 0x4 | 0x100 };
            GetMenuItemInfo(hm, (uint)i, true, ref fresh);
            bool sep = (fresh.fType & 0x800) != 0;
            res.Add(new MenuEntry(i, text, (fresh.fState & 0x3) != 0, fresh.hSubMenu != IntPtr.Zero, sep, fresh.wID));
        }
        return res;
    }

    /// BS_PUSHBUTTON, BS_DEFPUSHBUTTON, BS_SPLITBUTTON/BS_DEFSPLITBUTTON, BS_COMMANDLINK/BS_DEFCOMMANDLINK
    public static bool IsPushButton(IntPtr h)
    {
        long t = (long)GetWindowLongPtr(h, -16) & 0xF;
        return t == 0 || t == 1 || t == 0xC || t == 0xD || t == 0xE || t == 0xF;
    }

    /// SendMessageTimeout; on a timeout (or a hung target) the result is 0, like a real 0. Where 0 means something
    /// (a count, a handle, a state), use TrySend and handle the timeout.
    public static IntPtr Send(IntPtr h, uint msg, long w, long l, uint ms = 3000)
    {
        TrySend(h, msg, w, l, ms, out var r);
        return r;
    }

    /// false: the message was not delivered in time (target hung or busy); r is then 0.
    public static bool TrySend(IntPtr h, uint msg, long w, long l, uint ms, out IntPtr r)
    {
        if (SendMessageTimeout(h, msg, (IntPtr)w, (IntPtr)l, SMTO_ABORTIFHUNG, ms, out r) != IntPtr.Zero) return true;
        r = IntPtr.Zero;
        return false;
    }

    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);

    /// No cache: pids get reused, and the allowlist is keyed on the name.
    /// (Process.GetProcessById(...).ProcessName queries all processes every time, ~0.1 s per window.)
    /// If the process cannot be opened (SYSTEM, other account, higher integrity) the name comes from the process snapshot;
    /// a pid that is gone gives "?(exited)".
    public static string ProcName(int pid) => ProcName(pid, out _);

    /// opened = false: OpenProcess failed (the process is foreign to the agent or already gone).
    public static string ProcName(int pid, out bool opened) => ProcName(pid, out opened, out _);

    /// image = full path of the executable (null if the process cannot be opened): for path rules (allow_paths).
    public static string ProcName(int pid, out bool opened, out string image)
    {
        opened = false;
        image = ProcImage(pid);
        if (image != null) { opened = true; return Path.GetFileName(image); }
        return DecideWins.FallbackName(SnapshotName(pid));
    }

    /// Full path of a process's executable, null if it cannot be opened.
    public static string ProcImage(int pid)
    {
        var h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    // Process snapshot (pid -> parent + exe) reused for 500 ms so Wins.All(), allow_children ancestor checks and
    // ParentPids share a single kernel snapshot instead of taking one per window.
    static Dictionary<int, (int parent, string exe)> snapProcs;
    static long snapTick;
    static readonly object snapLock = new();

    static Dictionary<int, (int parent, string exe)> TakeProcessSnapshot()
    {
        var d = new Dictionary<int, (int, string)>();
        var s = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (s == IntPtr.Zero || s == (IntPtr)(-1)) return d;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(s, ref e); ok; ok = Process32NextW(s, ref e))
                d[(int)e.th32ProcessID] = ((int)e.th32ParentProcessID, e.szExeFile ?? "");
        }
        finally { CloseHandle(s); }
        return d;
    }

    static Dictionary<int, (int parent, string exe)> ProcessSnapshotFor(int needPid)
    {
        lock (snapLock)
        {
            long now = Environment.TickCount64;
            bool reused = snapProcs != null && now - snapTick < 500;
            if (!reused) { snapProcs = TakeProcessSnapshot(); snapTick = now; }
            if (needPid <= 0 || snapProcs.ContainsKey(needPid) || !reused) return snapProcs;
            snapProcs = TakeProcessSnapshot(); snapTick = now;
            return snapProcs;
        }
    }

    static Dictionary<int, (int parent, string exe)> ProcessSnapshotFor(HashSet<int> needPids)
    {
        lock (snapLock)
        {
            long now = Environment.TickCount64;
            bool reused = snapProcs != null && now - snapTick < 500;
            if (!reused) { snapProcs = TakeProcessSnapshot(); snapTick = now; }
            if (!reused || needPids.All(snapProcs.ContainsKey)) return snapProcs;
            snapProcs = TakeProcessSnapshot(); snapTick = now;
            return snapProcs;
        }
    }

    /// Executable name from the snapshot (works without opening the process); null = pid not running.
    /// A cached snapshot (younger than 500 ms) that does not know the pid is refreshed once.
    static string SnapshotName(int pid) =>
        ProcessSnapshotFor(pid).TryGetValue(pid, out var info) && info.exe != "" ? info.exe : null;

    static int ownIntegrity = int.MinValue;
    public static int OwnIntegrity() => ownIntegrity != int.MinValue ? ownIntegrity : (ownIntegrity = Integrity(Environment.ProcessId));

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int cls, out IntPtr buf, out int bytes);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(IntPtr p);

    /// WTS_CONNECTSTATE_CLASS of the agent's own session (0 = Active, 4 = Disconnected, ...); -1 = not readable.
    public static int SessionConnectState()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1 /* WTS_CURRENT_SESSION */, 8 /* WTSConnectState */, out var buf, out var n) || buf == IntPtr.Zero) return -1;
        try { return n >= 4 ? Marshal.ReadInt32(buf) : -1; }
        finally { WTSFreeMemory(buf); }
    }

    /// The agent's own session is locked; false also when Windows cannot say. UI Automation and window messages keep
    /// working behind the lock screen, only the screen itself does not show the windows.
    public static bool SessionLocked()
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, -1 /* WTS_CURRENT_SESSION */, 25 /* WTSSessionInfoEx */, out var buf, out var n) || buf == IntPtr.Zero) return false;
        try { return n >= 20 && Marshal.ReadInt32(buf) == 1 /* Level */ && Marshal.ReadInt32(buf, 16) == 0 /* SessionFlags: WTS_SESSIONSTATE_LOCK */; }
        finally { WTSFreeMemory(buf); }
    }

    [DllImport("wtsapi32.dll", SetLastError = true)]
    static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr info, out int count);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WTS_SESSION_INFO { public int SessionId; public IntPtr WinStationName; public int State; }

    static string SessionString(int session, int cls)
    {
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, cls, out var buf, out _) || buf == IntPtr.Zero) return null;
        try { return Marshal.PtrToStringUni(buf); }
        finally { WTSFreeMemory(buf); }
    }

    /// Desktop sessions (id, WTS state) of the given account on this machine, without session 0; null = not readable.
    public static List<(int Id, int State)> UserSessions(string domain, string user)
    {
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var info, out var count)) return null;
        var l = new List<(int, int)>();
        try
        {
            int size = Marshal.SizeOf<WTS_SESSION_INFO>();
            for (int i = 0; i < count; i++)
            {
                var si = Marshal.PtrToStructure<WTS_SESSION_INFO>(info + i * size);
                if (si.SessionId == 0) continue;
                if (string.Equals(SessionString(si.SessionId, 5 /* WTSUserName */), user, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(SessionString(si.SessionId, 7 /* WTSDomainName */), domain, StringComparison.OrdinalIgnoreCase))
                    l.Add((si.SessionId, si.State));
            }
        }
        finally { WTSFreeMemory(info); }
        return l;
    }

    // ------------------------------------------------------------ console input (act type on a console window)

    [DllImport("kernel32.dll", SetLastError = true)] static extern bool FreeConsole();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AttachConsole(uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
    struct INPUT_RECORD
    {
        [FieldOffset(0)] public ushort EventType;     // KEY_EVENT = 1
        [FieldOffset(4)] public int bKeyDown;
        [FieldOffset(8)] public ushort wRepeatCount;
        [FieldOffset(10)] public ushort wVirtualKeyCode;
        [FieldOffset(12)] public ushort wVirtualScanCode;
        [FieldOffset(14)] public char UnicodeChar;
        [FieldOffset(16)] public uint dwControlKeyState;
    }
    [DllImport("kernel32.dll", EntryPoint = "WriteConsoleInputW", SetLastError = true)]
    static extern bool WriteConsoleInput(IntPtr h, INPUT_RECORD[] buf, uint len, out uint written);
    [StructLayout(LayoutKind.Sequential)] struct COORD { public short X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SMALL_RECT { public short Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    struct CONSOLE_SCREEN_BUFFER_INFO { public COORD Size, Cursor; public ushort Attr; public SMALL_RECT Window; public COORD MaxSize; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetConsoleScreenBufferInfo(IntPtr h, out CONSOLE_SCREEN_BUFFER_INFO i);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool ReadConsoleOutputCharacterW(IntPtr h, StringBuilder sb, uint len, COORD at, out uint read);
    [DllImport("user32.dll")] static extern short VkKeyScanW(char c);

    static readonly object consoleLock = new();

    /// Writes text into the input buffer of the console of process pid (key down + key up per character), like typing
    /// at the keyboard, without any window or foreground. Returns the visible screen text when readScreen (after a short
    /// wait), else null. Throws ToolError on failure (other session/integrity level, no console).
    public static List<string> ConsoleWrite(int pid, IEnumerable<char> chars, bool readScreen, out int count)
    {
        count = 0;
        lock (consoleLock)
        {
            FreeConsole();   // the agent has no console; ignore the result
            IntPtr hin = (IntPtr)(-1), hout = (IntPtr)(-1);
            try
            {
                if (!AttachConsole((uint)pid))
                    throw new ToolError("console_attach_failed", "AttachConsole failed (error " + Marshal.GetLastWin32Error() +
                        "): the process has no console, is gone, or runs in another session or at a higher integrity level");
                hin = CreateFileW("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (hin == (IntPtr)(-1))
                    throw new ToolError("console_open_failed", "CONIN$ could not be opened (error " + Marshal.GetLastWin32Error() + ")");
                var recs = new List<INPUT_RECORD>();
                foreach (var c in chars)
                {
                    var (vk, ch, scan) = Decide.ConsoleKey(c);
                    if (scan) { short k = VkKeyScanW(c); vk = k == -1 ? (ushort)0 : (ushort)(k & 0xFF); }
                    foreach (var down in new[] { 1, 0 })
                        recs.Add(new INPUT_RECORD { EventType = 1, bKeyDown = down, wRepeatCount = 1, wVirtualKeyCode = vk, UnicodeChar = ch });
                    count++;
                }
                for (int off = 0; off < recs.Count; off += 256)
                {
                    var part = recs.Skip(off).Take(256).ToArray();
                    if (!WriteConsoleInput(hin, part, (uint)part.Length, out var wr) || wr != part.Length)
                        throw new ToolError("console_write_failed", "WriteConsoleInput failed (error " + Marshal.GetLastWin32Error() + ")");
                }
                if (!readScreen) return null;
                Thread.Sleep(300);
                hout = CreateFileW("CONOUT$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (hout == (IntPtr)(-1) || !GetConsoleScreenBufferInfo(hout, out var info)) return null;
                int width = info.Window.Right - info.Window.Left + 1;
                int top = Math.Max(info.Window.Top, info.Window.Bottom - 49);   // at most 50 lines
                var lines = new List<string>();
                for (int y = top; y <= info.Window.Bottom && width > 0; y++)
                {
                    var sb = new StringBuilder(width);
                    if (!ReadConsoleOutputCharacterW(hout, sb, (uint)width, new COORD { X = info.Window.Left, Y = (short)y }, out var rd)) break;
                    lines.Add(sb.ToString(0, (int)Math.Min(rd, (uint)sb.Length)));
                }
                return lines;
            }
            finally
            {
                if (hin != (IntPtr)(-1)) CloseHandle(hin);
                if (hout != (IntPtr)(-1)) CloseHandle(hout);
                FreeConsole();
            }
        }
    }
}

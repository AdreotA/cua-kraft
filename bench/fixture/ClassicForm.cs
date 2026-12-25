using System.Runtime.InteropServices;

namespace KraftFixture;

/// mode=classic: plain Win32 controls as in older programs (no WinForms accessibility behind them) and a title that changes
/// while the window stays.
///   SysTreeView32 #2000 "Root" > "Server", "Client": the program has no context menu for it, so WM_CONTEXTMENU ends at the
///     frame, which opens its own system menu when the point lies on the title bar
///   SysTreeView32 #2001 "Menu root": the frame opens a popup menu (Import, Export, Properties: a dialog one second
///     later) for it on WM_CONTEXTMENU
///   SysListView32 #2100 with rows=N rows and 7 columns; mode=slowcells: 32 columns, every cell takes 150 ms;
///     mode=slowrows: every cell takes 1 to 15 ms
///   edit "Filter": the label under it follows 300 ms after the last change; edits "First", "Second": nothing follows
///   button "Install": title "...: Installing", 1.5 s later "...: Completed"
/// Every WM_CONTEXTMENU is logged with its point and what lies there ("context 36,9 hit 2": the title bar).
sealed class ClassicForm : Form
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(int ex, string cls, string text, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr id, IntPtr inst, IntPtr param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, ref TVINSERT l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, ref LVITEM l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, ref LVCOLUMN l);
    [DllImport("user32.dll")] static extern IntPtr SendMessageW(IntPtr h, int m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr m);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr m, uint f, IntPtr id, string s);
    [DllImport("user32.dll")] static extern int TrackPopupMenu(IntPtr m, uint f, int x, int y, int r, IntPtr h, IntPtr rc);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TVINSERT { public IntPtr parent, after; public uint mask; public IntPtr item; public uint state, stateMask; public string text; public int max, image, selImage, children; public IntPtr param; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LVITEM { public uint mask; public int item, sub; public uint state, stateMask; public string text; public int max, image; public IntPtr param; public int indent, group; public uint cols; public IntPtr colsPtr, fmtPtr; public int groupIdx; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct LVCOLUMN { public uint mask; public int fmt, cx; public string text; public int max, sub, image, order, min, def, ideal; }

    const uint CHILD = 0x50000000 | 0x00800000 | 0x00010000;   // WS_CHILD | WS_VISIBLE | WS_BORDER | WS_TABSTOP
    readonly EventLog log;
    readonly int rows;
    readonly string title;
    readonly int cellMs, cols;
    readonly SlowCells slow = new();
    IntPtr menuTree;

    sealed class SlowCells : NativeWindow
    {
        public int Ms;
        protected override void WndProc(ref Message m) { if (m.Msg == 0x1073 /* LVM_GETITEMTEXTW */) Thread.Sleep(Ms); base.WndProc(ref m); }
    }

    public ClassicForm(int rows, string logFile, string title, int cellMs = 0, int cols = 7)
    {
        this.rows = rows; this.title = title; this.cellMs = cellMs; this.cols = cols;
        Text = title;
        ClientSize = new Size(900, 640);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(60, 60);
        var status = new Label { Name = "status", Text = "ready", AutoSize = false, Dock = DockStyle.Bottom, Height = 24 };
        log = new EventLog(logFile, status);

        var install = new Button { Name = "install", Text = "Install", Location = new Point(12, 12), Size = new Size(110, 28) };
        install.Click += (_, _) =>
        {
            Text = title + ": Installing";
            var t = new System.Windows.Forms.Timer { Interval = 1500 };
            t.Tick += (_, _) => { t.Dispose(); Text = title + ": Completed"; log.Write("completed"); };
            t.Start();
        };
        var filter = new TextBox { Name = "filter", AccessibleName = "Filter", Location = new Point(140, 14), Size = new Size(120, 28) };
        var first = new TextBox { Name = "first", AccessibleName = "First", Location = new Point(272, 14), Size = new Size(120, 28) };
        var second = new TextBox { Name = "second", AccessibleName = "Second", Location = new Point(404, 14), Size = new Size(120, 28) };
        var found = new Label { Name = "found", Text = "all", Location = new Point(536, 18), AutoSize = true };
        var late = new System.Windows.Forms.Timer { Interval = 300 };
        late.Tick += (_, _) => { late.Stop(); found.Text = "filter " + filter.Text; };
        filter.TextChanged += (_, _) => { late.Stop(); late.Start(); };
        Controls.AddRange(new Control[] { install, filter, first, second, found, status });
        Shown += (_, _) => log.Write("shown");
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Tree(2000, 12, "Root", "Server", "Client");
        menuTree = Tree(2001, 222, "Menu root");
        var lv = CreateWindowExW(0, "SysListView32", "", CHILD | 0x1 /* REPORT */ | 0x8 /* SHOWSELALWAYS */, 432, 50, 456, 540, Handle, 2100, 0, 0);
        for (int c = 0; c < cols; c++)
        {
            var col = new LVCOLUMN { mask = 0x2 | 0x4 | 0x8, cx = 90, text = "Column " + (c + 1), sub = c };
            SendMessageW(lv, 0x1061 /* LVM_INSERTCOLUMNW */, c, ref col);
        }
        for (int r = 0; r < rows; r++)
        {
            var it = new LVITEM { mask = 0x1, item = r, text = "Alarm " + (r + 1).ToString("D3") };
            SendMessageW(lv, 0x104D /* LVM_INSERTITEMW */, 0, ref it);
            for (int c = 1; c < cols; c++)
            {
                var sub = new LVITEM { mask = 0x1, item = r, sub = c, text = "r" + (r + 1) + "c" + (c + 1) };
                SendMessageW(lv, 0x1074 /* LVM_SETITEMTEXTW */, r, ref sub);
            }
        }
        if (cellMs > 0) { slow.Ms = cellMs; slow.AssignHandle(lv); }
    }

    IntPtr Tree(int id, int x, string root, params string[] children)
    {
        var tv = CreateWindowExW(0, "SysTreeView32", "", CHILD | 0x1 | 0x2 | 0x4 | 0x20 /* HASBUTTONS | HASLINES | LINESATROOT | SHOWSELALWAYS */, x, 50, 200, 380, Handle, id, 0, 0);
        IntPtr Add(IntPtr parent, string text)
        {
            var ins = new TVINSERT { parent = parent, after = -0xFFFE /* TVI_LAST */, mask = 0x1 | 0x8, text = text, state = 0x20, stateMask = 0x20 /* TVIS_EXPANDED */ };
            return SendMessageW(tv, 0x1132 /* TVM_INSERTITEMW */, 0, ref ins);
        }
        var r = Add(-0x10000 /* TVI_ROOT */, root);
        foreach (var c in children) Add(r, c);
        SendMessageW(tv, 0x1102 /* TVM_EXPAND */, 2, r);
        return tv;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x007B /* WM_CONTEXTMENU */)
        {
            long p = (long)m.LParam;
            log.Write("context " + (m.WParam == menuTree ? "menu tree " : "") + (short)p + "," + (short)(p >> 16) +
                      " hit " + SendMessageW(Handle, 0x0084 /* WM_NCHITTEST */, 0, m.LParam));
        }
        if (m.Msg == 0x007B && m.WParam == menuTree && menuTree != 0)
        {
            var menu = CreatePopupMenu();
            AppendMenuW(menu, 0, 1, "&Import..."); AppendMenuW(menu, 0, 2, "&Export..."); AppendMenuW(menu, 0, 3, "&Properties...");
            int cmd = TrackPopupMenu(menu, 0x100 /* TPM_RETURNCMD */, 300, 300, 0, Handle, 0);
            DestroyMenu(menu);
            if (cmd == 3) MainForm.ShowLate("Properties");
            else log.Write("tree menu:" + cmd);
            return;
        }
        base.WndProc(ref m);
    }
}

/// mode=slow: a small dialog whose accessibility answers late (every query costs the UI thread some time), as seen on an
/// installer's confirmation dialog. Ordinary window messages are answered in between. mode=hung: no message is answered
/// any more once the window is shown.
sealed class SlowForm : Form
{
    const int WM_GETOBJECT = 0x003D, DelayMs = 600;

    sealed class SlowButton : Button
    {
        readonly int delay;
        public SlowButton(int delay) { this.delay = delay; }
        protected override void WndProc(ref Message m) { if (m.Msg == WM_GETOBJECT) Thread.Sleep(delay); base.WndProc(ref m); }
    }

    readonly bool rootFast;

    /// rootFast: only the buttons answer late, the window itself at once.
    public SlowForm(string logFile, string title, bool rootFast = false, bool hung = false)
    {
        this.rootFast = rootFast;
        int delay = rootFast ? 2500 : DelayMs;
        Text = title;
        ClientSize = new Size(360, 120);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(80, 80);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        var status = new Label { Name = "status", Text = "Really continue?", Location = new Point(12, 16), AutoSize = true };
        var log = new EventLog(logFile, new Label());
        var yes = new SlowButton(delay) { Text = "&Yes", Location = new Point(150, 70), Size = new Size(90, 28) };
        var no = new SlowButton(delay) { Text = "&No", Location = new Point(250, 70), Size = new Size(90, 28) };
        yes.Click += (_, _) => log.Write("yes");
        no.Click += (_, _) => log.Write("no");
        Controls.AddRange(new Control[] { yes, no, status });
        Shown += (_, _) => { log.Write("shown"); if (hung) { Refresh(); Thread.Sleep(60_000); } };
    }

    protected override void WndProc(ref Message m) { if (m.Msg == WM_GETOBJECT && !rootFast) Thread.Sleep(DelayMs); base.WndProc(ref m); }
}

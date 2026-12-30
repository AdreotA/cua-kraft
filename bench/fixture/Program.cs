namespace KraftFixture;

/// Neutral test window. Arguments (all optional): rows=N (list view rows, default 2000), log=FILE (append one line per
/// reaction: "<ms since start> <event>"), title=TEXT (window title, default "Kraft Fixture"), mode=classic|slowrows|slowcells|slow|slowbuttons|hung|wpf
/// (other test windows, see ClassicForm.cs and WpfWindow.cs; default: the window of the benchmark).
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var opt = args.Select(a => a.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].TrimStart('-').ToLowerInvariant(), p => p[1]);
        int rows = opt.TryGetValue("rows", out var r) && int.TryParse(r, out var n) ? Math.Clamp(n, 1, 100_000) : 2000;
        ApplicationConfiguration.Initialize();
        string log = opt.GetValueOrDefault("log"), title = opt.GetValueOrDefault("title") ?? "Kraft Fixture";
        if (opt.GetValueOrDefault("mode") == "wpf") { WpfWindow.Run(log, title); return 0; }
        Application.Run(opt.GetValueOrDefault("mode") switch
        {
            "classic" => new ClassicForm(rows, log, title),
            "slowrows" => new ClassicForm(rows, log, title, cellMs: 1),
            "slowcells" => new ClassicForm(rows, log, title, cellMs: 150, cols: 32),
            "slow" => new SlowForm(log, title),
            "slowbuttons" => new SlowForm(log, title, rootFast: true),
            "hung" => new SlowForm(log, title, hung: true),
            "canvas" => new CanvasForm(log, title),
            _ => new MainForm(rows, log, title),
        });
        return 0;
    }
}

sealed class EventLog
{
    readonly string file;
    readonly System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    readonly Label status;

    public EventLog(string file, Label status) { this.file = file; this.status = status; }

    public void Write(string ev)
    {
        status.Text = ev;
        if (file == null) return;
        // one short append per event, opened and closed each time so a reader sees it at once
        for (int i = 0; i < 20; i++)
        {
            try { File.AppendAllText(file, clock.ElapsedMilliseconds + " " + ev + Environment.NewLine); return; }
            catch (IOException) { Thread.Sleep(10); }
        }
    }
}

sealed class MainForm : Form
{
    readonly EventLog log;

    public MainForm(int rows, string logFile, string title)
    {
        Text = title;
        Name = "fixture";
        ClientSize = new Size(900, 640);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(40, 40);

        var status = new Label { Name = "status", Text = "ready", AutoSize = false, Dock = DockStyle.Bottom, Height = 24, BorderStyle = BorderStyle.Fixed3D };
        log = new EventLog(logFile, status);

        // menu bar
        var menu = new MenuStrip { Name = "menuBar" };
        var file = new ToolStripMenuItem("&File");
        file.DropDownItems.Add(new ToolStripMenuItem("&Reset", null, (_, _) => Reset()));
        file.DropDownItems.Add(new ToolStripMenuItem("&Print...", null, (_, _) => ShowLate("Print")));
        file.DropDownItems.Add(new ToolStripMenuItem("Pu&blish...", null, (_, _) => { log.Write("publish"); ShowLate("Publish"); }));
        file.DropDownItems.Add(new ToolStripMenuItem("Re&build", null, (_, _) => { Thread.Sleep(3500); log.Write("rebuilt"); }));
        file.DropDownItems.Add(new ToolStripMenuItem("E&xit", null, (_, _) => Close()));
        var view = new ToolStripMenuItem("&View");
        var sort = new ToolStripMenuItem("&Sort");
        sort.DropDownItems.Add(new ToolStripMenuItem("By &name", null, (_, _) => log.Write("menu:sort:name")));
        sort.DropDownItems.Add(new ToolStripMenuItem("By &size", null, (_, _) => log.Write("menu:sort:size")));
        view.DropDownItems.Add(sort);
        menu.Items.AddRange(new ToolStripItem[] { file, view });
        MainMenuStrip = menu;

        // two groups with a button of the same name each (duplicate names)
        var source = new GroupBox { Name = "sourceGroup", Text = "Source", Location = new Point(12, 36), Size = new Size(200, 70) };
        var applySource = new Button { Name = "applySource", Text = "Apply", Location = new Point(12, 26), Size = new Size(90, 28) };
        applySource.Click += (_, _) => log.Write("apply:source");
        source.Controls.Add(applySource);
        var target = new GroupBox { Name = "targetGroup", Text = "Target", Location = new Point(224, 36), Size = new Size(200, 70) };
        var applyTarget = new Button { Name = "applyTarget", Text = "Apply", Location = new Point(12, 26), Size = new Size(90, 28) };
        applyTarget.Click += (_, _) => log.Write("apply:target");
        target.Controls.Add(applyTarget);

        // combo box without name, label or automation id
        var combo = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(440, 62), Size = new Size(160, 28) };
        combo.Items.AddRange(new object[] { "Red", "Green", "Blue", "Yellow" });
        combo.SelectedIndexChanged += (_, _) => log.Write("combo:" + combo.SelectedItem);

        var check = new CheckBox { Name = "enabledCheck", Text = "Enabled", Location = new Point(620, 62), AutoSize = true };
        check.CheckedChanged += (_, _) => log.Write("check:" + (check.Checked ? "on" : "off"));

        var notes = new TextBox { Name = "notes", AccessibleName = "Notes", Location = new Point(12, 118), Size = new Size(412, 28) };
        var save = new Button { Name = "save", Text = "Save", Location = new Point(440, 116), Size = new Size(90, 28) };
        save.Click += (_, _) => log.Write("save:" + notes.Text);
        var settings = new Button { Name = "settings", Text = "Settings...", Location = new Point(540, 116), Size = new Size(110, 28) };
        settings.Click += (_, _) => ShowSettings();

        // large list view with a context menu
        var list = new ListView { Name = "items", AccessibleName = "Items", View = View.Details, FullRowSelect = true, HideSelection = false,
            Location = new Point(12, 158), Size = new Size(876, 446), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom };
        list.Columns.Add("Name", 220); list.Columns.Add("Size", 120); list.Columns.Add("Kind", 160);
        list.BeginUpdate();
        string[] kinds = { "Document", "Image", "Archive", "Folder" };
        for (int i = 1; i <= rows; i++)
            list.Items.Add(new ListViewItem(new[] { "Item " + i.ToString("D4"), (i * 37 % 9000 + 1) + " KB", kinds[i % kinds.Length] }));
        list.EndUpdate();
        list.SelectedIndexChanged += (_, _) => { if (list.SelectedItems.Count == 1) log.Write("select:" + list.SelectedItems[0].Text); };
        var ctx = new ContextMenuStrip { Name = "itemsMenu" };
        foreach (var verb in new[] { "Open", "Rename", "Delete" })
            ctx.Items.Add(new ToolStripMenuItem(verb, null, (_, _) =>
                log.Write("context:" + verb.ToLowerInvariant() + ":" + (list.SelectedItems.Count > 0 ? list.SelectedItems[0].Text : "none"))));
        list.ContextMenuStrip = ctx;

        Controls.AddRange(new Control[] { list, source, target, combo, check, notes, save, settings, status, menu });
        Shown += (_, _) => log.Write("shown");
    }

    void Reset() => log.Write("reset");

    /// A command that shows nothing at first and opens its dialog a second later (a slow program).
    internal static void ShowLate(string title)
    {
        var t = new System.Windows.Forms.Timer { Interval = 1000 };
        t.Tick += (_, _) => { t.Dispose(); new Form { Text = title, ClientSize = new Size(240, 80) }.Show(); };
        t.Start();
    }

    void ShowSettings()
    {
        using var dlg = new Form { Text = "Settings", Name = "settingsDialog", FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false,
            ShowInTaskbar = false, StartPosition = FormStartPosition.CenterParent, ClientSize = new Size(360, 150) };
        var label = new Label { Text = "Display name:", Location = new Point(12, 18), AutoSize = true };
        var name = new TextBox { Name = "displayName", Location = new Point(12, 40), Size = new Size(336, 28) };
        var ok = new Button { Name = "ok", Text = "OK", DialogResult = DialogResult.OK, Location = new Point(176, 100), Size = new Size(80, 30) };
        var cancel = new Button { Name = "cancel", Text = "Cancel", DialogResult = DialogResult.Cancel, Location = new Point(268, 100), Size = new Size(80, 30) };
        dlg.Controls.AddRange(new Control[] { label, name, ok, cancel });
        dlg.AcceptButton = ok; dlg.CancelButton = cancel;
        log.Write("dialog:open");
        var res = dlg.ShowDialog(this);
        log.Write(res == DialogResult.OK ? "dialog:ok:" + name.Text : "dialog:cancel");
    }
}

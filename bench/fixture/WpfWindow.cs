using C = System.Windows.Controls;
using W = System.Windows;

namespace KraftFixture;

/// mode=wpf: a WPF window. Its open menus are popups, which UI Automation shows below the window as elements without a
/// menu role.
///   menu bar File: "Reset" (status changes), "Print..." (dialog one second later), "Quiet" (nothing happens)
///   list with "Row 1" to "Row 3"
static class WpfWindow
{
    public static void Run(string logFile, string title)
    {
        var status = new C.TextBlock { Text = "ready" };
        var shown = new Label();
        shown.TextChanged += (_, _) => status.Text = shown.Text;
        var log = new EventLog(logFile, shown);
        var file = new C.MenuItem { Header = "_File" };
        void Add(string header, Action run)
        {
            var item = new C.MenuItem { Header = header };
            item.Click += (_, _) => run();
            file.Items.Add(item);
        }
        Add("_Reset", () => log.Write("reset"));
        Add("_Print...", () => MainForm.ShowLate("Print"));
        Add("_Quiet", () => { });
        var bar = new C.Menu();
        bar.Items.Add(file);
        var list = new C.ListBox();
        for (int i = 1; i <= 3; i++) list.Items.Add("Row " + i);
        var panel = new C.DockPanel();
        C.DockPanel.SetDock(bar, C.Dock.Top);
        C.DockPanel.SetDock(status, C.Dock.Bottom);
        panel.Children.Add(bar);
        panel.Children.Add(status);
        panel.Children.Add(list);
        var window = new W.Window { Title = title, Width = 480, Height = 320, Left = 60, Top = 60, Content = panel };
        window.ContentRendered += (_, _) => log.Write("shown");
        new W.Application().Run(window);
    }
}

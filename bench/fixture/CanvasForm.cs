using System.Drawing;

namespace KraftFixture;

/// mode=canvas: pure owner-drawn window with zero child controls (no readable UIA controls beyond the window frame).
/// Used to verify visual fallback (read visual:"auto"), coordinate clicks/double-click/right-click/drag/scroll,
/// keyboard chords, Unicode typing, and pixel-diff verification on a real desktop.
sealed class CanvasForm : Form
{
    readonly EventLog log;
    readonly Rectangle box = new(80, 80, 180, 90);
    Color fill = Color.FromArgb(40, 160, 80);
    string caption = "IDLE";
    bool dragging;
    Point dragStart;
    string typed = "";

    public CanvasForm(string logFile, string title)
    {
        Text = title;
        Name = "canvasFixture";
        ClientSize = new Size(640, 420);
        StartPosition = FormStartPosition.Manual;
        Location = new Point(120, 120);
        DoubleBuffered = true;
        KeyPreview = true;
        // EventLog writes to file only (no Label control, so the window exposes zero readable UIA controls).
        log = new EventLog(logFile, new Label());

        MouseDown += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                dragging = true;
                dragStart = e.Location;
            }
            else if (e.Button == MouseButtons.Right)
            {
                fill = Color.FromArgb(180, 60, 200);
                caption = "RIGHT " + e.X + "," + e.Y;
                Invalidate();
                log.Write("canvas:right_click");
            }
        };
        MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Left || !dragging) return;
            dragging = false;
            int dx = Math.Abs(e.X - dragStart.X), dy = Math.Abs(e.Y - dragStart.Y);
            if (dx >= 40 || dy >= 40)
            {
                fill = Color.FromArgb(220, 120, 30);
                caption = "DRAG " + dx + "x" + dy;
                Invalidate();
                log.Write("canvas:drag");
            }
            else
            {
                fill = box.Contains(e.Location) ? Color.FromArgb(30, 110, 220) : Color.FromArgb(200, 50, 50);
                caption = (box.Contains(e.Location) ? "BOX " : "OUT ") + e.X + "," + e.Y;
                Invalidate();
                log.Write(box.Contains(e.Location) ? "canvas:box_click" : "canvas:click");
            }
        };
        MouseDoubleClick += (_, e) =>
        {
            if (e.Button != MouseButtons.Left) return;
            fill = Color.FromArgb(20, 180, 180);
            caption = "DBL " + e.X + "," + e.Y;
            Invalidate();
            log.Write("canvas:double_click");
        };
        MouseWheel += (_, e) =>
        {
            fill = e.Delta > 0 ? Color.FromArgb(60, 200, 120) : Color.FromArgb(120, 80, 220);
            caption = "SCROLL " + e.Delta;
            Invalidate();
            log.Write(e.Delta > 0 ? "canvas:scroll_up" : "canvas:scroll_down");
        };
        KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.K)
            {
                fill = Color.FromArgb(240, 200, 30);
                caption = "CTRL+K";
                Invalidate();
                log.Write("canvas:key:ctrl+k");
                e.SuppressKeyPress = true;
            }
            else if (e.KeyCode == Keys.Return)
            {
                fill = Color.FromArgb(50, 190, 240);
                caption = "ENTER:" + typed;
                Invalidate();
                log.Write("canvas:enter:" + typed);
                e.SuppressKeyPress = true;
            }
        };
        KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar))
            {
                typed += e.KeyChar;
                fill = Color.FromArgb(90, 90, 230);
                caption = "TEXT:" + typed;
                Invalidate();
                log.Write("canvas:text:" + typed);
            }
        };
        Shown += (_, _) => log.Write("shown");
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        e.Graphics.Clear(Color.FromArgb(245, 245, 248));
        using var brush = new SolidBrush(fill);
        e.Graphics.FillRectangle(brush, box);
        using var pen = new Pen(Color.Black, 2);
        e.Graphics.DrawRectangle(pen, box);
        using var bigBrush = new SolidBrush(Color.FromArgb(30, 30, 35));
        using var font = new Font("Segoe UI", 18, FontStyle.Bold);
        e.Graphics.DrawString(caption, font, bigBrush, 80, 200);
    }
}

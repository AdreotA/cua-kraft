using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Kraft;

/// Own captures (issues 2, 6, 9, 10): screen crop if the window is unobstructed (always fully rendered,
/// DPI-virtualized windows too, at their real size), otherwise PrintWindow(PW_RENDERFULLCONTENT) with a stability check.
/// Edge lines that only PrintWindow returns black (DWM border of classic windows) are trimmed (border_trimmed).
/// Everything in physical screen pixels; image point -> screen: sx = rect.x + ix / scale. Nothing is cached.
static partial class Capture
{
    [DllImport("dwmapi.dll")] static extern int DwmGetCompositionTimingInfo(IntPtr hwnd, byte[] info);
    [DllImport("kernel32.dll")] static extern bool QueryPerformanceCounter(out long count);
    [DllImport("kernel32.dll")] static extern bool QueryPerformanceFrequency(out long freq);

    /// Milliseconds since DWM last composed the desktop (DWM_TIMING_INFO.qpcCompose, packed struct of 292 bytes,
    /// qpcCompose at offset 48); null if not available.
    static long? ComposeAgeMs()
    {
        try
        {
            var buf = new byte[292];
            BitConverter.GetBytes(292).CopyTo(buf, 0);
            if (DwmGetCompositionTimingInfo(IntPtr.Zero, buf) != 0) return null;
            long compose = BitConverter.ToInt64(buf, 48);
            if (compose <= 0 || !QueryPerformanceCounter(out var now) || !QueryPerformanceFrequency(out var f) || f <= 0) return null;
            return (now - compose) * 1000 / f;
        }
        catch { return null; }
    }

    [DllImport("user32.dll")] static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("gdi32.dll")] static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr hwnd, out Native.RECT rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("user32.dll")] static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr d);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr h, int idx, System.Text.StringBuilder buf, int len, out int need);
    [DllImport("user32.dll")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr ctx);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromPoint(Native.POINT pt, uint flags);

    const uint SRCCOPY = 0x00CC0020, CAPTUREBLT = 0x40000000, PW_RENDERFULLCONTENT = 0x2;
    const uint GW_HWNDPREV = 3;

    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, byte[] inputs, int size);
    [DllImport("user32.dll")] static extern bool RedrawWindow(IntPtr h, IntPtr rect, IntPtr rgn, uint flags);

    public static JsonObject Run(JsonObject a)
    {
        if (!a.Bool("restore", false) || a["window"] == null) return Take(a);
        var w = Wins.Resolve(a["window"]);
        if (!w.Min) return Take(a);
        // Minimized windows do not paint: show it without activating, take the image, put it back
        if (!Native.Responsive(w.H, 1500)) throw new ToolError("hung", "Window is not responding; it cannot be restored for an image");
        ShowWindowAsync(w.H, 4 /* SW_SHOWNOACTIVATE */);
        try
        {
            var dl = new Deadline(3000);
            while (Native.IsIconic(w.H) && !dl.Over) Thread.Sleep(50);
            if (Native.IsIconic(w.H)) throw new ToolError("minimized", "Window stays minimized (the program does not restore it, e.g. a tray program)");
            Thread.Sleep(400);   // let it paint
            var res = Take(a);
            res["restored"] = true;
            return res;
        }
        finally { ShowWindowAsync(w.H, 7 /* SW_SHOWMINNOACTIVE */); }
    }

    /// DWM has not drawn the desktop for a while (display off, VM console nobody views): the screen then still holds the
    /// old image. Wake the display with an empty mouse movement (0,0: the pointer stays) and ask all windows to paint.
    /// Returns the new age of the composition, at most 2.5 s later.
    static long? WakeDesktop()
    {
        var inp = new byte[40];                     // INPUT (x64): type 0 = mouse, dwFlags at offset 20
        BitConverter.GetBytes(0x0001u /* MOUSEEVENTF_MOVE */).CopyTo(inp, 20);
        SendInput(1, inp, inp.Length);
        RedrawWindow(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 /* INVALIDATE | ERASE | ALLCHILDREN */);
        var dl = new Deadline(2500);
        long? age;
        do { Thread.Sleep(150); age = ComposeAgeMs(); } while (age is long a && DecideWins.ComposeStale(a) && !dl.Over);
        if (age is long n && !DecideWins.ComposeStale(n)) Thread.Sleep(500);   // the windows paint one after the other
        return age;
    }

    /// No visible window of another program lies over this one.
    internal static bool Unobstructed(IntPtr h) => Occluders(h, Frame(h)).Count == 0;

    /// Wakes the display if the desktop was last composed at least minAgeMs ago (see WakeDesktop); false if it was
    /// drawn recently, the age is unknown, or the session is not active (nothing to wake there).
    internal static bool WakeIfIdle(long minAgeMs)
    {
        if (DecideWins.ScreenMayBeStale(Native.SessionConnectState())) return false;
        if (ComposeAgeMs() is not long age || age < minAgeMs) return false;
        WakeDesktop();
        return true;
    }

    static readonly object captureGate = new();
    static readonly Dictionary<string, DecideVisual.CaptureInfo> captures = new(StringComparer.Ordinal);
    static readonly Queue<string> captureOrder = new();
    static int captureSeq;

    static string StoreCapture(long hwnd, Native.RECT rc, Native.RECT rawFrame, double scale, int imgW, int imgH)
    {
        lock (captureGate)
        {
            var id = "c" + (++captureSeq);
            captures[id] = new DecideVisual.CaptureInfo(hwnd, rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top,
                rawFrame.Left, rawFrame.Top, scale, imgW, imgH);
            captureOrder.Enqueue(id);
            while (captureOrder.Count > 200)
                if (captureOrder.TryDequeue(out var old)) captures.Remove(old);
            return id;
        }
    }

    public static DecideVisual.CaptureInfo GetCapture(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (captureGate) return captures.TryGetValue(id, out var info) ? info : null;
    }

    /// Ensures the interactive desktop is available for foreground SendInput (not locked or on a secure UAC desktop).
    public static void CheckScreenInteractive() => ScreenAvailable();

    /// Lightweight in-process raw 24bpp window capture for visual change verification (no JPEG/PNG encoding).
    public static (byte[] buf, int w, int h, int stride, Native.RECT rc) GrabWindowRaw(IntPtr h)
    {
        try
        {
            var a = new JsonObject { ["window"] = (long)h };
            var (bmp, rc, _, _, _, _) = TakeBitmap(a);
            using (bmp)
            {
                var buf = Bytes(bmp);
                return (buf, bmp.Width, bmp.Height, buf.Length / Math.Max(1, bmp.Height), rc);
            }
        }
        catch { return default; }
    }

    /// Captures a window screenshot and attaches _image + geometry metadata to an existing tool result (for visual fallback / after_read).
    public static bool AttachVisual(JsonObject target, long hwnd, int maxDim, int quality, bool fallback, string reason,
                                    string fieldName = "screenshot")
    {
        try
        {
            var shot = Take(new JsonObject
            {
                ["window"] = hwnd, ["format"] = "jpeg",
                ["quality"] = Math.Clamp(quality, 1, 100),
                ["max_dim"] = Math.Max(0, maxDim),
            });
            if (shot["_image"] is JsonObject img) { shot.Remove("_image"); target["_image"] = img; }
            var meta = new JsonObject();
            foreach (var k in new[] { "capture_id", "width", "height", "rect", "scale", "method", "complete" })
                if (shot[k] != null) meta[k] = shot[k].DeepClone();
            target[fieldName] = meta;
            if (fallback) target["visual_fallback"] = true;
            if (!string.IsNullOrEmpty(reason)) target["visual_reason"] = reason;
            return true;
        }
        catch (Exception ex)
        {
            target["visual_error"] = ex.Message;
            return false;
        }
    }

    /// Direct in-process window capture for the action recorder: runs the exact same allowlist, PrintWindow, border-trim
    /// and capture-filter pipeline as screenshot, without PNG encoding, Base64 roundtrip, and PNG decoding.
    public static Bitmap GrabWindow(IntPtr h, out Native.RECT rc)
    {
        var a = new JsonObject { ["window"] = (long)h };
        var (bmp, rect, _, _, _, _) = TakeBitmap(a);
        rc = rect;
        return bmp;
    }

    static JsonObject Take(JsonObject a)
    {
        var dl = new Deadline(0);
        var fmt = (a.Str("format") ?? "jpeg").ToLowerInvariant();
        if (fmt == "jpg") fmt = "jpeg";
        if (fmt != "jpeg" && fmt != "png") throw new ToolError("bad_args", "format: jpeg or png");
        int quality = Math.Clamp(a.Int("quality", 80), 1, 100);
        int maxDim = Math.Max(0, a.Int("max_dim", 0));
        var (bmp, rc, res, used, complete, check) = TakeBitmap(a);
        long capMs = dl.Ms;
        double scale = 1.0;
        if (maxDim > 0 && Math.Max(bmp.Width, bmp.Height) > maxDim)
        {
            scale = (double)maxDim / Math.Max(bmp.Width, bmp.Height);
            var sm = Resize(bmp, Math.Max(1, (int)Math.Round(bmp.Width * scale)), Math.Max(1, (int)Math.Round(bmp.Height * scale)));
            bmp.Dispose();
            bmp = sm;
        }
        int imgW = bmp.Width, imgH = bmp.Height;
        byte[] data;
        using (bmp)
        {
            res["width"] = imgW; res["height"] = imgH;
            data = Encode(bmp, fmt, quality);
        }
        if (res["hwnd"] is JsonValue hv && hv.TryGetValue<long>(out var capHwnd))
        {
            var rawFrame = Frame(new IntPtr(capHwnd));
            res["capture_id"] = StoreCapture(capHwnd, rc, rawFrame, scale, imgW, imgH);
        }
        res["rect"] = new JsonArray(rc.Left, rc.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
        res["scale"] = Math.Round(scale, 6);
        res["method"] = used;
        res["complete"] = complete;
        res["complete_check"] = check;
        res["format"] = fmt;
        res["bytes"] = data.Length;
        long encMs = dl.Ms - capMs;
        res["_image"] = new JsonObject { ["mimeType"] = "image/" + fmt, ["data"] = Convert.ToBase64String(data) };
        res["ms"] = dl.Ms;
        res["t"] = new JsonObject { ["capture"] = capMs, ["encode"] = encMs, ["base64"] = dl.Ms - capMs - encMs };
        if (res["_tcap"] is JsonObject tcap) { res.Remove("_tcap"); foreach (var kv in tcap.ToList()) { tcap.Remove(kv.Key); ((JsonObject)res["t"])[kv.Key] = kv.Value; } }
        if (scale != 1.0)
        {
            var dh = "Image downscaled: screen point = rect[0..1] + image point / scale (kraft never converts on its own)";
            res["hint"] = res["hint"] is JsonNode oh ? (string)oh + ". " + dh : dh;
        }
        return res;
    }

    static (Bitmap bmp, Native.RECT rc, JsonObject res, string used, bool complete, string check) TakeBitmap(JsonObject a)
    {
        var method = (a.Str("method") ?? "auto").ToLowerInvariant();
        if (method != "auto" && method != "screen" && method != "printwindow") throw new ToolError("bad_args", "method: auto, screen or printwindow");
        int[] region = null;
        if (a["region"] is JsonArray ra)
        {
            if (ra.Count != 4) throw new ToolError("bad_args", "region: [x,y,w,h]");
            region = ra.Select(x => Decide.ArgLong(x) is long v and >= int.MinValue and <= int.MaxValue ? (int)v : throw J.Bad("region", "four whole numbers [x,y,w,h]", x)).ToArray();
            if (region[2] <= 0 || region[3] <= 0) throw new ToolError("bad_args", "region: w and h must be > 0");
        }
        // Desktop only on explicit request: a mistyped or cua-style argument (pid, window_id) must not silently
        // return an image of the whole screen
        bool desktop = a.Bool("desktop", false);
        if (desktop && a["window"] != null) throw new ToolError("bad_args", "either window or desktop:true");
        if (!desktop && a["window"] == null)
            throw new ToolError("bad_args", "window missing (hwnd or {title|title_contains|process|class|pid}); whole screen only with desktop:true");
        var res = new JsonObject();
        Bitmap bmp;
        Native.RECT rc;
        string used;
        bool complete = true;
        string check;
        Win win = null;

        if (desktop)
        {
            if (!Config.DesktopCapture) throw new ToolError("not_allowed", "Desktop captures are disabled in config.json (desktop_capture)");
            ScreenAvailable();
            int vx = GetSystemMetrics(76), vy = GetSystemMetrics(77), vw = GetSystemMetrics(78), vh = GetSystemMetrics(79);
            rc = new Native.RECT { Left = vx, Top = vy, Right = vx + vw, Bottom = vy + vh };
            if (region != null)
            {
                var want = new Native.RECT { Left = region[0], Top = region[1], Right = region[0] + region[2], Bottom = region[1] + region[3] };
                rc = Intersect(rc, want);
                if (Empty(rc)) throw new ToolError("bad_args", "region lies outside the screen");
            }
            // A session that is not Active (disconnected, console display off) may still deliver an old image without an error.
            int state = Native.SessionConnectState();
            if (DecideWins.ScreenMayBeStale(state))
            {
                res["screen_stale_possible"] = true;
                res["hint"] = DecideWins.StaleHint(state);
            }
            var age = ComposeAgeMs();
            if (!DecideWins.ScreenMayBeStale(state) && age is long old && DecideWins.ComposeStale(old))
            {
                age = WakeDesktop();
                if (age is long fresh && !DecideWins.ComposeStale(fresh)) res["screen_refreshed"] = "was last drawn " + old / 1000 + " s ago, display woken for this image";
            }
            if (age != null) res["compose_age_s"] = age.Value / 1000;
            if (!DecideWins.ScreenMayBeStale(state) && age is long ag && DecideWins.ComposeStale(ag))
            {
                res["screen_stale_possible"] = true;
                long a2 = ag;
                res["hint"] = "the desktop was last drawn " + a2 / 1000 + " s ago (display off or a VM console nobody views): the image " +
                              "may be old. Window images with method printwindow are drawn fresh";
            }
            try { bmp = Screen(rc); }
            catch (ToolError e) when (e.Code == "capture_failed")
            { throw new ToolError(e.Code, e.Message + StateSuffix(state), e.Extra); }
            used = "screen";
            check = "screen crop";
            res["desktop"] = true;
        }
        else
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var w = win = Wins.Resolve(a["window"]);
            long tResolve = sw.ElapsedMilliseconds;
            int[] virtTrim = null;
            res["hwnd"] = (long)w.H; res["process"] = w.Proc; res["title"] = w.Title;
            res["dpi"] = Native.GetDpiForWindow(w.H); res["monitor_dpi"] = Native.MonitorDpi(w.H);
            res["dpi_awareness"] = Native.Awareness(w.H) switch { 0 => "unaware", 1 => "system", 2 => "per_monitor", _ => "?" };
            var frame = Frame(w.H);
            var occ = Occluders(w.H, frame);
            res["occluded"] = occ.Count > 0;
            if (occ.Count > 0)
                res["occluders"] = new JsonArray(occ.GroupBy(o => o).Select(g => (JsonNode)new JsonObject { ["process"] = g.Key, ["count"] = g.Count() }).ToArray());
            bool onScreen = OnScreen(frame);
            bool canScreen = !w.Min && occ.Count == 0 && onScreen;
            if (method == "screen" && !canScreen)
            {
                if (w.Min) throw new ToolError("minimized", "Window is minimized; use method printwindow or auto");
                if (!onScreen) throw new ToolError("occluded", "Window does not lie entirely on one screen; use method printwindow or auto");
                throw new ToolError("occluded", "Window is occluded; use method printwindow or auto", new JsonObject { ["occluders"] = res["occluders"]?.DeepClone() });
            }
            if (w.Min) throw new ToolError("minimized", "Window is minimized; minimized windows do not paint (PrintWindow then returns only the title bar). " +
                "screenshot with restore:true restores it without activating, takes the image and minimizes it again");
            bmp = null; rc = frame; used = null; check = null;
            long tPrep = sw.ElapsedMilliseconds, tGrab;
            bool useScreen = method == "screen" || (method == "auto" && canScreen);
            int conn = Native.SessionConnectState();
            string noScreen = !useScreen || !Decide.PreferWindowCapture(method, conn, Native.SessionLocked()) ? null
                : conn == 4 ? "Session disconnected" : "Screen is locked";
            if (useScreen && noScreen == null)
            {
                // a UAC prompt or a lock screen the session state does not tell: the window itself can still be drawn
                try { ScreenAvailable(); }
                catch (ToolError e) when (method == "auto" && e.Code == "screen_unavailable") { noScreen = e.Message; }
            }
            if (noScreen != null)
            {
                res["method_fallback"] = "printwindow";
                res["method_fallback_reason"] = noScreen;
            }
            else if (useScreen)
            {
                tPrep = sw.ElapsedMilliseconds;
                try { bmp = Screen(frame); }
                catch (ToolError e) when (e.Code == "capture_failed")
                {
                    // e.g. RDP client minimised / session without a display: the screen cannot be read, the window itself can
                    var st = StateSuffix(Native.SessionConnectState());
                    if (method != "auto") throw new ToolError(e.Code, e.Message + st, e.Extra);
                    res["method_fallback"] = "printwindow";
                    res["method_fallback_reason"] = e.Message + st;
                }
                if (bmp != null) { used = "screen"; check = "screen crop, window unobstructed"; }
                if (bmp != null && method == "auto" && Uniform(bmp))
                {
                    // Display off, power saving or a black image: the screen does not show the window. Use PrintWindow.
                    bmp.Dispose(); bmp = null;
                    res["screen_fallback"] = "screen crop is uniform (display off?), used PrintWindow";
                }
            }
            if (bmp == null)
            {
                if (!Native.Responsive(w.H, 1500)) throw new ToolError("hung", "Window is not responding; PrintWindow would hang");
                var virt = Native.GetDpiForWindow(w.H) != Native.MonitorDpi(w.H);
                bmp = PrintStable(w.H, frame, virt, a.Bool("pw_physical", false), a.Bool("stable", false), out complete, out check, out var tries, out virtTrim);
                res["printwindow_tries"] = tries;
                if (virt) res["dpi_virtualized"] = true;
                used = "printwindow";
            }
            tGrab = sw.ElapsedMilliseconds;
            // Black edge lines the window does not paint (DWM border, missing in PrintWindow's image): not part of the
            // visible window. rect shrinks with them, so image point -> screen stays exact.
            var t = virtTrim ?? BorderTrim(bmp);
            if (t[0] + t[1] + t[2] + t[3] > 0)
            {
                var cut = Crop(bmp, t[0], t[1], bmp.Width - t[0] - t[2], bmp.Height - t[1] - t[3]);
                bmp.Dispose();
                bmp = cut;
                frame = new Native.RECT { Left = frame.Left + t[0], Top = frame.Top + t[1], Right = frame.Right - t[2], Bottom = frame.Bottom - t[3] };
                res["border_trimmed"] = new JsonArray(t[0], t[1], t[2], t[3]);
            }
            res["_tcap"] = new JsonObject { ["resolve"] = tResolve, ["prep"] = tPrep - tResolve, ["grab"] = tGrab - tPrep, ["trim"] = sw.ElapsedMilliseconds - tGrab };
            rc = frame;
            if (region != null)
            {
                rc = SubRect(frame, region);
                var cut = Crop(bmp, rc.Left - frame.Left, rc.Top - frame.Top, rc.Right - rc.Left, rc.Bottom - rc.Top);
                bmp.Dispose();
                bmp = cut;
            }
        }
        var finalBuf = Bytes(bmp);
        if (Uniform(finalBuf, bmp.Width, bmp.Height)) { complete = false; check = "image is uniform" + (used == "screen" ? " (display off or locked?)" : ""); }
        else if (complete && used == "printwindow" && region == null && ClientIsUniform(win.H, rc, finalBuf, bmp.Width, bmp.Height, out int clientRgb))
        {
            complete = false;
            check = Decide.UniformClientCheck(clientRgb);
        }
        // Extension point: capture filters (e.g. redaction) at full resolution, before downscaling and encoding.
        // An error in a filter discards the image (no unfiltered image leaves the machine).
        if (Extensions.CaptureFilters.Count > 0)
        {
            var cc = new CaptureContext { Image = bmp, Window = win, Rect = rc, Args = a, Result = res };
            try { foreach (var f in Extensions.CaptureFilters) f.Apply(cc); }
            catch (Exception e) when (e is not ToolError) { bmp.Dispose(); throw new ToolError("filter_failed", "Capture filter " + e.GetType().Name + ": " + e.Message); }
            catch { bmp.Dispose(); throw; }
            bmp = cc.Image;
        }
        return (bmp, rc, res, used, complete, check);
    }

    // ------------------------------------------------------------ Geometry

    /// Visible window frame without invisible borders/shadows (physical pixels, DWM never uses virtualized coordinates)
    public static Native.RECT Frame(IntPtr h)
    {
        if (Native.DwmGetWindowRect(h, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out Native.RECT r, Marshal.SizeOf<Native.RECT>()) == 0 && !Empty(r)) return r;
        Native.GetWindowRect(h, out r);
        return r;
    }

    static bool ClientIsUniform(IntPtr hwnd, Native.RECT frame, byte[] buf, int width, int height, out int color)
    {
        color = 0;
        var origin = new Native.POINT();
        if (!GetClientRect(hwnd, out var client) || !Native.ClientToScreen(hwnd, ref origin)) return false;
        int x = origin.X - frame.Left, y = origin.Y - frame.Top;
        if (x < 0 || y < 0 || x + client.Right > width || y + client.Bottom > height) return false;
        int stride = buf.Length / height;
        return Decide.UniformClient(client.Right, client.Bottom, (i, j) =>
        {
            int o = (y + j) * stride + (x + i) * 3;
            // Format24bppRgb stores channels in B, G, R byte order.
            return (buf[o + 2] << 16) | (buf[o + 1] << 8) | buf[o];
        }, out color);
    }

    static bool Empty(Native.RECT r) => r.Right <= r.Left || r.Bottom <= r.Top;

    static Native.RECT Intersect(Native.RECT a, Native.RECT b) => new()
    { Left = Math.Max(a.Left, b.Left), Top = Math.Max(a.Top, b.Top), Right = Math.Min(a.Right, b.Right), Bottom = Math.Min(a.Bottom, b.Bottom) };

    static Native.RECT SubRect(Native.RECT frame, int[] region)
    {
        var r = Intersect(frame, new Native.RECT
        { Left = frame.Left + region[0], Top = frame.Top + region[1], Right = frame.Left + region[0] + region[2], Bottom = frame.Top + region[1] + region[3] });
        if (Empty(r)) throw new ToolError("bad_args", "region lies outside the window image (window pixels from the top-left corner)");
        return r;
    }

    static bool OnScreen(Native.RECT r)
    {
        foreach (var (x, y) in new[] { (r.Left, r.Top), (r.Right - 1, r.Top), (r.Left, r.Bottom - 1), (r.Right - 1, r.Bottom - 1) })
            if (MonitorFromPoint(new Native.POINT { X = x, Y = y }, 0 /* MONITOR_DEFAULTTONULL */) == IntPtr.Zero) return false;
        return true;
    }

    /// Visible top-level windows above the target (Z order) that intersect its frame. Process names only.
    static List<string> Occluders(IntPtr h, Native.RECT frame)
    {
        var res = new List<string>();
        var cur = Native.GetWindow(h, GW_HWNDPREV);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 2000)
        {
            if (Native.IsWindowVisible(cur) && !Native.Cloaked(cur) && !Native.IsIconic(cur))
            {
                var r = Frame(cur);
                if (!Empty(r) && !Empty(Intersect(r, frame)) && !Transparent(cur))
                    res.Add(Native.ProcName(Native.Pid(cur)));
            }
            cur = Native.GetWindow(cur, GW_HWNDPREV);
        }
        return res;
    }

    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(IntPtr h, out uint key, out byte alpha, out uint flags);

    /// Fully transparent layered windows (alpha 0) paint nothing
    static bool Transparent(IntPtr h)
    {
        long ex = (long)Native.GetWindowLongPtr(h, -20);
        if ((ex & 0x80000 /* WS_EX_LAYERED */) == 0) return false;
        return GetLayeredWindowAttributes(h, out _, out var alpha, out var fl) && (fl & 0x2 /* LWA_ALPHA */) != 0 && alpha == 0;
    }

    // ------------------------------------------------------------ Capture

    /// Locked screen or secure desktop (UAC): the screen then does not show the windows.
    static void ScreenAvailable()
    {
        var d = OpenInputDesktop(0, false, 0x0001 /* DESKTOP_READOBJECTS */);
        if (d == IntPtr.Zero) throw new ToolError("screen_unavailable", "Input desktop not readable (locked or UAC prompt)");
        try
        {
            var sb = new System.Text.StringBuilder(64);
            if (!GetUserObjectInformation(d, 2 /* UOI_NAME */, sb, sb.Capacity * 2, out _) || !sb.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase))
                throw new ToolError("screen_unavailable", "Input desktop is '" + sb + "' (locked or UAC prompt)");
        }
        finally { CloseDesktop(d); }
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero && Native.ProcName(Native.Pid(fg)).Equals("LockApp.exe", StringComparison.OrdinalIgnoreCase))
            throw new ToolError("screen_unavailable", "Screen is locked");
    }

    static string StateSuffix(int state) => state < 0 ? "" : " (session state: " + DecideWins.ConnectStateName(state) + ")";

    static Bitmap Screen(Native.RECT r)
    {
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        var dst = g.GetHdc();
        var src = GetDC(IntPtr.Zero);
        try
        {
            if (!BitBlt(dst, 0, 0, w, h, src, r.Left, r.Top, SRCCOPY | CAPTUREBLT))
                throw new ToolError("capture_failed", "BitBlt from screen failed (" + Marshal.GetLastWin32Error() + ")");
        }
        finally { ReleaseDC(IntPtr.Zero, src); g.ReleaseHdc(dst); }
        return bmp;
    }

    /// PrintWindow(PW_RENDERFULLCONTENT) of the whole window, cropped to the visible frame.
    /// DPI-virtualized windows (unaware/system on a monitor with different DPI) render at their logical size:
    /// then capture in the window's DPI context and scale to the physical size (as DWM does on screen).
    /// trim: for a DPI-virtualized window the border lines to trim, found in the logical image (scaling first would
    /// blur the black line into a dark gray one that no longer counts as black) and converted to physical pixels
    /// (rounded up); otherwise null (the caller looks at the physical image).
    static Bitmap PrintOnce(IntPtr h, Native.RECT frame, bool virt, bool forcePhysical, out int[] trim)
    {
        Native.GetWindowRect(h, out var wr);   // physical (process is PerMonitorV2)
        int pw = wr.Right - wr.Left, ph = wr.Bottom - wr.Top;
        Bitmap full;
        trim = null;
        if (virt && !forcePhysical)
        {
            var aw = Native.GetWindowDpiAwarenessContext(h);
            var old = SetThreadDpiAwarenessContext(aw);
            Native.RECT lr;
            try { Native.GetWindowRect(h, out lr); }
            finally { SetThreadDpiAwarenessContext(old); }
            int lw = lr.Right - lr.Left, lh = lr.Bottom - lr.Top;
            using var logical = Print(h, lw, lh, aw);
            double fx = (double)pw / Math.Max(1, lw), fy = (double)ph / Math.Max(1, lh);
            int lx = (int)Math.Round((frame.Left - wr.Left) / fx), ly = (int)Math.Round((frame.Top - wr.Top) / fy);
            int lx2 = (int)Math.Round((frame.Right - wr.Left) / fx), ly2 = (int)Math.Round((frame.Bottom - wr.Top) / fy);
            if (lx2 - lx > 0 && ly2 - ly > 0)
            {
                using var lframe = Crop(logical, lx, ly, lx2 - lx, ly2 - ly);
                var tl = BorderTrim(lframe);
                trim = new[] { (int)Math.Ceiling(tl[0] * fx), (int)Math.Ceiling(tl[1] * fy), (int)Math.Ceiling(tl[2] * fx), (int)Math.Ceiling(tl[3] * fy) };
            }
            full = Resize(logical, pw, ph);
        }
        else full = Print(h, pw, ph, IntPtr.Zero);
        var cut = Crop(full, frame.Left - wr.Left, frame.Top - wr.Top, frame.Right - frame.Left, frame.Bottom - frame.Top);
        full.Dispose();
        return cut;
    }

    static Bitmap Print(IntPtr h, int w, int hh, IntPtr ctx)
    {
        var bmp = new Bitmap(Math.Max(1, w), Math.Max(1, hh), PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.White);
        var dc = g.GetHdc();
        IntPtr old = IntPtr.Zero;
        if (ctx != IntPtr.Zero) old = SetThreadDpiAwarenessContext(ctx);
        try
        {
            if (!PrintWindow(h, dc, PW_RENDERFULLCONTENT))
                throw new ToolError("capture_failed", "PrintWindow failed");
        }
        finally { if (ctx != IntPtr.Zero) SetThreadDpiAwarenessContext(old); g.ReleaseHdc(dc); }
        return bmp;
    }

    /// One capture is enough when it shows content. Only a blank capture (the whole image or the client area one colour,
    /// e.g. black or white before the window painted) is repeated: up to 5 captures 100 ms apart, until two consecutive
    /// ones are pixel-identical. stable: always compare captures like that (window known to be still painting).
    static Bitmap PrintStable(IntPtr h, Native.RECT frame, bool virt, bool forcePhysical, bool stable, out bool complete, out string check, out int tries, out int[] trim)
    {
        var prev = PrintOnce(h, frame, virt, forcePhysical, out trim);
        tries = 1;
        if (!stable && !Blank(h, frame, prev))
        {
            complete = true;
            check = "PrintWindow, 1 capture with content";
            return prev;
        }
        while (tries < 5)
        {
            Thread.Sleep(100);
            var cur = PrintOnce(h, frame, virt, forcePhysical, out trim);
            tries++;
            if (Same(prev, cur)) { prev.Dispose(); complete = true; check = "PrintWindow, " + tries + " captures, last two pixel-identical"; return cur; }
            prev.Dispose();
            prev = cur;
        }
        complete = false;
        check = "unstable: PrintWindow returned no two identical images in 5 captures (window still painting or changing)";
        return prev;
    }

    /// A capture that shows nothing yet: the whole image one colour, or its client area one colour.
    static bool Blank(IntPtr h, Native.RECT frame, Bitmap b)
    {
        var buf = Bytes(b);
        return Uniform(buf, b.Width, b.Height) || ClientIsUniform(h, frame, buf, b.Width, b.Height, out _);
    }

    // ------------------------------------------------------------ Image helpers

    static Bitmap Crop(Bitmap src, int x, int y, int w, int h)
    {
        var r = Rectangle.Intersect(new Rectangle(x, y, w, h), new Rectangle(0, 0, src.Width, src.Height));
        if (r.Width <= 0 || r.Height <= 0) throw new ToolError("capture_failed", "Crop is empty");
        return src.Clone(r, PixelFormat.Format24bppRgb);
    }

    static Bitmap Resize(Bitmap src, int w, int h)
    {
        var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using var g = Graphics.FromImage(dst);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.CompositingMode = CompositingMode.SourceCopy;
        using var ia = new ImageAttributes();
        ia.SetWrapMode(WrapMode.TileFlipXY);
        g.DrawImage(src, new Rectangle(0, 0, w, h), 0, 0, src.Width, src.Height, GraphicsUnit.Pixel, ia);
        return dst;
    }

    static byte[] Bytes(Bitmap b)
    {
        var d = b.LockBits(new Rectangle(0, 0, b.Width, b.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var buf = new byte[d.Stride * d.Height];
            Marshal.Copy(d.Scan0, buf, 0, buf.Length);
            return buf;
        }
        finally { b.UnlockBits(d); }
    }

    static bool Same(Bitmap a, Bitmap b) =>
        a.Width == b.Width && a.Height == b.Height && Bytes(a).AsSpan().SequenceEqual(Bytes(b));

    /// Lines to trim per side {left, top, right, bottom}, see Decide.EdgeTrim, with two meanings of black, the larger
    /// trim per side wins (measured 30.11.2026): near-black (channels <= 40) for the border of a Windows 11 dark theme
    /// (on screen 8 to 32, Edge paints its own in 32 next to content 51), and exactly black (<= 2) because PrintWindow
    /// returns the unpainted DWM border as (0,0,0), also next to dark content (Windows Terminal 12,12,12), where
    /// near-black would count the content too and keep the border.
    static int[] BorderTrim(Bitmap b)
    {
        int w = b.Width, h = b.Height;
        if (w < 8 || h < 8) return new int[4];
        var buf = Bytes(b);
        int stride = buf.Length / h;
        int[] Trim(int black)
        {
            bool Black(int x, int y) { int o = y * stride + x * 3; return buf[o] <= black && buf[o + 1] <= black && buf[o + 2] <= black; }
            double Dark(int side, int i)
            {
                int n = 0, len = side % 2 == 0 ? h : w;
                for (int j = 0; j < len; j++)
                    if (side switch { 0 => Black(i, j), 1 => Black(j, i), 2 => Black(w - 1 - i, j), _ => Black(j, h - 1 - i) }) n++;
                return (double)n / len;
            }
            return Decide.EdgeTrim(Dark, w, h);
        }
        var near = Trim(40);
        var exact = Trim(2);
        return new[] { Math.Max(near[0], exact[0]), Math.Max(near[1], exact[1]), Math.Max(near[2], exact[2]), Math.Max(near[3], exact[3]) };
    }

    /// All samples (40x40 grid) equal -> blank image
    static bool Uniform(Bitmap b) => Uniform(Bytes(b), b.Width, b.Height);

    static bool Uniform(byte[] buf, int width, int height)
    {
        int stride = buf.Length / height;
        int first = -1;
        for (int i = 0; i < 40; i++)
            for (int j = 0; j < 40; j++)
            {
                int x = (int)((long)width * j / 40), y = (int)((long)height * i / 40);
                int o = y * stride + x * 3;
                int v = buf[o] | buf[o + 1] << 8 | buf[o + 2] << 16;
                if (first < 0) first = v;
                else if (v != first) return false;
            }
        return true;
    }

    static ImageCodecInfo jpegEnc;

    static byte[] Encode(Bitmap b, string fmt, int quality)
    {
        // JPEG of a window is usually 30 to 150 KB: start with a buffer of that size instead of growing it step by step
        using var ms = new MemoryStream(Math.Max(64 * 1024, b.Width * b.Height / 8));
        if (fmt == "png") b.Save(ms, ImageFormat.Png);
        else
        {
            var enc = jpegEnc ??= ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            b.Save(ms, enc, ep);
        }
        return ms.ToArray();
    }
}

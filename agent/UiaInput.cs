using System.Diagnostics;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Visual/coordinate pointer and keyboard input with visual + window effect verification (part of static partial class Uia).
static partial class Uia
{
    static JsonObject VisualAct(Win w, JsonObject a, string action, string verifyMode, string afterRead,
                                bool afterCompact, string visualMode, Stopwatch t0, long hungMs,
                                string fallbackReason = null, string fallbackFromAction = null)
    {
        if (w.Min) throw new ToolError("minimized", "Window is minimized; restore it before visual or keyboard input");
        var deliveryReq = DecideVisual.ParseDeliveryMode(a.Str("delivery"))
            ?? throw new ToolError("bad_args", "delivery: auto | background | foreground");
        var coordsMode = DecideVisual.ParseCoordsMode(a.Str("coords"))
            ?? throw new ToolError("bad_args", "coords: window | screen");
        bool restoreFocus = a.Bool("restore_focus", false);
        int respectUserMs = Math.Clamp(a.Int("respect_user_ms", 0), 0, 60_000);
        int verifyMs = a["verify_ms"] != null
            ? Math.Min(a.Int("verify_ms", 1500), 15000)
            : verifyMode == "fast" ? 500 : 1500;
        int quietMs = a["quiet_ms"] != null ? Math.Max(0, a.Int("quiet_ms", 0))
            : verifyMode == "fast" ? 250 : 500;

        // Parse action-specific inputs
        List<DecideVisual.KeySpec> keyMods = null;
        DecideVisual.KeySpec keyMain = null;
        string keyCanonical = null;
        string typeText = null;
        bool secret = a.Bool("secret", false);
        int delta = a.Int("delta", -3);
        bool horizontal = a.Bool("horizontal", false);
        int dragSteps = Math.Clamp(a.Int("steps", 12), 2, 60);

        if (action == "key")
        {
            var kn = a["keys"] ?? a["text"] ?? throw new ToolError("bad_args", "keys missing (e.g. \"ctrl+s\", \"return\", \"escape\")");
            if (!DecideVisual.ParseKeysArg(kn, out keyMods, out keyMain, out keyCanonical, out var kerr))
                throw new ToolError("bad_args", kerr);
        }
        else if (action == "type")
        {
            typeText = a.Str("text") ?? throw new ToolError("bad_args", "text missing");
        }
        else if (action == "scroll" && delta == 0)
        {
            throw new ToolError("bad_args", "delta must be non-zero (positive = up, negative = down)");
        }

        // Resolve point(s) if pointer action
        int sx = 0, sy = 0, tx = 0, ty = 0;
        bool hasPoint = false;
        JsonObject targetInfo = null;
        var winFrame = Capture.Frame(w.H);
        int winW = winFrame.Right - winFrame.Left, winH = winFrame.Bottom - winFrame.Top;

        if (DecideVisual.IsPointerAction(action))
        {
            DecideVisual.CaptureInfo cap = null;
            if (a.Str("capture_id") is string cid)
            {
                cap = Capture.GetCapture(cid)
                    ?? throw new ToolError("bad_args", "unknown or expired capture_id \"" + cid + "\"; take a fresh screenshot or read with visual:\"auto\"");
                if (cap.Hwnd != (long)w.H)
                    throw new ToolError("bad_args", "capture_id \"" + cid + "\" belongs to another window");
            }
            double scale = a["scale"] != null
                ? (DecideVisual.ArgDouble(a["scale"]) ?? throw J.Bad("scale", "a positive number", a["scale"]))
                : 1.0;

            bool explicitXY = a["x"] != null || a["y"] != null;
            if (fallbackReason == null && a["target"] != null)
            {
                // Try UIA element center first for double_click / right_click / move / scroll / drag
                try
                {
                    int tmo = Math.Min(a.Int("timeout_ms", 10000), 120000);
                    var dl = new Deadline(tmo);
                    var el = Ready(w, a["target"], dl, tmo, needEnabled: true, out var eid);
                    if (Get(el, P_Rect) is double[] er && er.Length == 4 && er[2] > 0 && er[3] > 0)
                    {
                        sx = (int)Math.Round(er[0] + er[2] / 2);
                        sy = (int)Math.Round(er[1] + er[3] / 2);
                        hasPoint = true;
                        targetInfo = Describe(el, eid);
                        LastTargetRect = er;
                    }
                    else if (!explicitXY)
                        throw new ToolError("no_rect", "Target element has no screen rectangle");
                    else
                        fallbackReason = "no_rect";
                }
                catch (ToolError te) when (explicitXY && te.Code is "not_found" or "uia_timeout")
                {
                    fallbackReason = te.Code;
                }
            }

            if (!hasPoint)
            {
                if (explicitXY)
                {
                    if (a["x"] == null || a["y"] == null) throw new ToolError("bad_args", "both x and y are required");
                    double x = DecideVisual.ArgDouble(a["x"]) ?? throw J.Bad("x", "a number", a["x"]);
                    double y = DecideVisual.ArgDouble(a["y"]) ?? throw J.Bad("y", "a number", a["y"]);
                    if (!DecideVisual.ResolvePoint(x, y, coordsMode, scale, winFrame.Left, winFrame.Top, winW, winH, cap, out sx, out sy, out var perr))
                        throw new ToolError("bad_args", perr);
                    hasPoint = true;
                }
                else if (action == "scroll")
                {
                    // Default scroll point: center of the window
                    sx = winFrame.Left + winW / 2;
                    sy = winFrame.Top + winH / 2;
                    hasPoint = true;
                }
                else
                {
                    throw new ToolError("bad_args", action + " requires target or x and y coordinates");
                }
            }

            if (action == "drag")
            {
                if (a["to_x"] == null || a["to_y"] == null)
                    throw new ToolError("bad_args", "drag requires to_x and to_y coordinates");
                double dx2 = DecideVisual.ArgDouble(a["to_x"]) ?? throw J.Bad("to_x", "a number", a["to_x"]);
                double dy2 = DecideVisual.ArgDouble(a["to_y"]) ?? throw J.Bad("to_y", "a number", a["to_y"]);
                if (!DecideVisual.ResolvePoint(dx2, dy2, coordsMode, scale, winFrame.Left, winFrame.Top, winW, winH, cap, out tx, out ty, out var terr))
                    throw new ToolError("bad_args", "to_x/to_y: " + terr);
                LastTargetRect = new double[] { Math.Min(sx, tx) - 8, Math.Min(sy, ty) - 8, Math.Abs(tx - sx) + 16, Math.Abs(ty - sy) + 16 };
            }
            else if (LastTargetRect == null)
            {
                LastTargetRect = new double[] { sx - 12, sy - 12, 24, 24 };
            }
        }

        // Choose delivery strategy
        bool hasForeignChild = Native.HasForeignChild(w.H, w.Pid);
        bool isFg = Native.GetForegroundWindow() == w.H;
        bool hasMods = keyMods != null && keyMods.Count > 0;
        string strategy = DecideVisual.ChooseDelivery(deliveryReq, action, w.Cls, hasForeignChild, isFg, hasMods);
        if (strategy == "unsupported")
            throw new ToolError("background_unavailable",
                action + (hasMods ? " with modifier keys (" + keyCanonical + ")" : "") +
                " cannot be delivered in the background; use delivery:\"auto\" or \"foreground\"");

        // Prepare verification state before executing input
        var beforeWins = verifyMode == "none" ? null : Wins.All();
        var beforeSet = beforeWins?.Select(x => x.H).ToHashSet();
        using var evWatch = verifyMode == "none" ? null : WinEvents.WatchProcess(w.Pid);
        var beforeRaw = verifyMode == "none" ? default : Capture.GrabWindowRaw(w.H);

        IntPtr prevFg = IntPtr.Zero;
        Native.POINT? prevCursor = null;
        bool activatedForeground = false;
        string usedDelivery = null;
        string method = null;
        int typedChars = 0;

        void RunBackground()
        {
            usedDelivery = "background";
            switch (action)
            {
                case "click":
                case "double_click":
                case "right_click":
                    var hit = NativeInput.PostPointClick(w.H, sx, sy, right: action == "right_click", doubleClick: action == "double_click", out _);
                    method = "PostMessage(" + Native.Class(hit) + ")";
                    break;
                case "move":
                    var mh = NativeInput.PostPointMove(w.H, sx, sy, out _);
                    method = "PostMessage(WM_MOUSEMOVE," + Native.Class(mh) + ")";
                    break;
                case "scroll":
                    var sh = NativeInput.PostPointScroll(w.H, sx, sy, delta, horizontal, out _);
                    method = "PostMessage(" + (horizontal ? "WM_MOUSEHWHEEL" : "WM_MOUSEWHEEL") + "," + Native.Class(sh) + ")";
                    break;
                case "key":
                    NativeInput.PostSingleKey(w.H, keyMain);
                    method = "PostMessage(WM_KEYDOWN/UP," + keyCanonical + ")";
                    break;
            }
        }

        void RunForeground()
        {
            Capture.CheckScreenInteractive();
            if (respectUserMs > 0 && NativeInput.IdleMs() is long idle and >= 0 && idle < respectUserMs)
                throw new ToolError("user_active",
                    "User moved the mouse or typed " + idle + " ms ago (respect_user_ms=" + respectUserMs + "); foreground input skipped",
                    new JsonObject { ["idle_ms"] = idle });
            if (restoreFocus && prevCursor == null) prevCursor = NativeInput.CursorPos();
            if (!NativeInput.BringToFront(w.H, w.Pid, out var pfg))
                throw new ToolError("focus_failed", "Could not bring window to foreground for input");
            if (!activatedForeground) { prevFg = pfg; activatedForeground = true; }
            Thread.Sleep(35);

            // Re-read window frame after activation and verify the target point is unobstructed
            if (hasPoint)
            {
                var topAt = NativeInput.TopWindowAt(sx, sy);
                if (topAt != IntPtr.Zero && topAt != w.H && Native.Pid(topAt) != w.Pid)
                {
                    var occProc = Native.ProcName(Native.Pid(topAt));
                    throw new ToolError("occluded",
                        $"Target point ({sx},{sy}) is covered by another window ({occProc}); input refused",
                        new JsonObject { ["occluder"] = occProc });
                }
            }

            usedDelivery = usedDelivery == "background" ? "background->foreground" : "foreground";
            switch (action)
            {
                case "click":
                    NativeInput.SendMouseClick(sx, sy, right: false, doubleClick: false);
                    method = "SendInput(click)";
                    break;
                case "double_click":
                    NativeInput.SendMouseClick(sx, sy, right: false, doubleClick: true);
                    method = "SendInput(double_click)";
                    break;
                case "right_click":
                    NativeInput.SendMouseClick(sx, sy, right: true, doubleClick: false);
                    method = "SendInput(right_click)";
                    break;
                case "drag":
                    NativeInput.SendMouseDrag(sx, sy, tx, ty, dragSteps);
                    method = "SendInput(drag)";
                    break;
                case "scroll":
                    NativeInput.SendMouseScroll(sx, sy, delta, horizontal);
                    method = "SendInput(" + (horizontal ? "hscroll" : "scroll") + ")";
                    break;
                case "move":
                    NativeInput.SendMouseMove(sx, sy);
                    method = "SendInput(move)";
                    break;
                case "key":
                    NativeInput.SendKeyChord(keyMods, keyMain);
                    method = "SendInput(key:" + keyCanonical + ")";
                    break;
                case "type":
                    typedChars = NativeInput.SendUnicodeText(typeText);
                    method = "SendInput(unicode)";
                    break;
            }
        }

        string effect = "sent";
        bool verified = false;
        bool reacted = false;
        bool quietExit = false;
        List<Win> opened = new();
        List<Win> closed = new();
        DecideVisual.PixelDiff pixelDiff = null;

        bool CheckChange(out bool closedSelf)
        {
            closedSelf = !Native.IsWindow(w.H);
            if (closedSelf) return true;
            if (beforeWins != null)
            {
                Wins.PollDiff(beforeWins, beforeSet, out var op, out var cl);
                var opAllowed = op.Where(x => x.Allowed && (x.Pid == w.Pid || x.IsMenu || x.Owner == w.H)).ToList();
                if (opAllowed.Count > 0) { opened = opAllowed; closed = cl; return true; }
                closed = cl;
            }
            if (beforeRaw.buf != null)
            {
                var cur = Capture.GrabWindowRaw(w.H);
                if (cur.buf != null)
                {
                    var diff = DecideVisual.ComparePixels(beforeRaw.buf, beforeRaw.w, beforeRaw.h, beforeRaw.stride,
                                                          cur.buf, cur.w, cur.h, cur.stride);
                    if (diff.Changed) { pixelDiff = diff; return true; }
                }
            }
            return false;
        }

        long evSeq0 = evWatch?.Seq ?? 0;
        long actStart = t0.ElapsedMilliseconds;
        try
        {
            if (strategy == "background")
            {
                RunBackground();
            }
            else if (strategy == "foreground")
            {
                RunForeground();
            }
            else   // background_then_foreground
            {
                RunBackground();
                if (verifyMode != "none")
                {
                    var probeDl = new Deadline(250);
                    bool bgHit = false;
                    while (!probeDl.Over)
                    {
                        WinEvents.Sleep(60);
                        if (CheckChange(out _)) { bgHit = true; break; }
                        if (evWatch != null && evWatch.Seq > evSeq0) { reacted = true; bgHit = true; break; }
                    }
                    if (!bgHit) RunForeground();
                }
            }

            long actDone = t0.ElapsedMilliseconds;

            if (verifyMode != "none")
            {
                var vdl = new Deadline(verifyMs);
                long lastEvTime = 0;
                long lastEvSeq = evWatch?.Seq ?? evSeq0;
                bool anyChange = false;
                bool selfClosed = false;

                while (true)
                {
                    if (CheckChange(out selfClosed))
                    {
                        anyChange = true;
                        break;
                    }
                    long curSeq = evWatch?.Seq ?? evSeq0;
                    if (curSeq > lastEvSeq) { lastEvSeq = curSeq; lastEvTime = vdl.Ms; reacted = true; }
                    if (vdl.Over) break;
                    if (quietMs > 0 && vdl.Ms - lastEvTime >= quietMs && vdl.Ms >= Math.Min(quietMs, 250))
                    {
                        quietExit = true;
                        break;
                    }
                    int sleep = (int)Math.Min(80, Math.Max(15, vdl.Left));
                    WinEvents.Sleep(sleep);
                }

                if (evWatch != null && evWatch.Seq > evSeq0) reacted = true;

                if (selfClosed) { effect = "window_closed"; verified = true; }
                else if (opened.Count > 0) { effect = "window_opened"; verified = true; }
                else if (anyChange)
                {
                    effect = "changed";
                    verified = true;
                    // Brief settle before capturing after_read so animations/repaints finish
                    if (afterRead != null) Thread.Sleep(80);
                }
                else
                {
                    effect = "unchanged";
                    verified = false;
                }
            }

            long verifyDone = t0.ElapsedMilliseconds;

            var res = new JsonObject
            {
                ["action"] = action,
                ["method"] = method,
                ["delivery"] = usedDelivery,
                ["effect"] = effect,
                ["verified"] = verified,
            };
            if (reacted) res["reacted"] = true;
            if (quietExit) res["quiet_exit"] = true;
            if (hungMs > 0) res["waited_hung_ms"] = hungMs;
            if (fallbackReason != null)
            {
                res["method_fallback"] = "visual_point";
                res["method_fallback_reason"] = fallbackReason;
                if (fallbackFromAction != null && fallbackFromAction != action) res["requested_action"] = fallbackFromAction;
            }
            if (hasPoint)
            {
                res["point"] = new JsonArray(sx, sy);
                res["window_point"] = new JsonArray(sx - winFrame.Left, sy - winFrame.Top);
            }
            if (action == "drag")
            {
                res["to_point"] = new JsonArray(tx, ty);
                res["to_window_point"] = new JsonArray(tx - winFrame.Left, ty - winFrame.Top);
            }
            if (action == "scroll") { res["delta"] = delta; if (horizontal) res["horizontal"] = true; }
            if (action == "key") res["keys"] = keyCanonical;
            if (action == "type") { res["chars"] = typedChars; if (secret) res["secret"] = true; }
            if (targetInfo != null) res["target"] = targetInfo;
            if (pixelDiff != null && pixelDiff.Changed)
            {
                var vc = new JsonObject { ["pixels"] = pixelDiff.ChangedPixels, ["percent"] = pixelDiff.Percent };
                if (pixelDiff.Region != null) vc["region"] = new JsonArray(pixelDiff.Region[0], pixelDiff.Region[1], pixelDiff.Region[2], pixelDiff.Region[3]);
                res["visual_change"] = vc;
            }
            if (opened.Count > 0) res["opened"] = Wins.Listing(opened, 8);
            if (closed.Count > 0) res["closed"] = new JsonArray(closed.Where(x => x.Allowed).Select(x => (JsonNode)new JsonObject { ["hwnd"] = (long)x.H, ["title"] = x.Title }).ToArray());
            if (beforeWins != null) HiddenOpened(beforeWins, res);
            if (effect == "unchanged")
                res["hint"] = "Visual input sent, no pixel or window change detected; inspect with read visual:\"auto\" or screenshot before repeating";
            res["ms"] = t0.ElapsedMilliseconds;
            res["t"] = new JsonObject { ["prep"] = actStart, ["action"] = actDone - actStart, ["verify"] = verifyDone - actDone };

            if (afterRead != null)
            {
                string effectiveVisual = visualMode ?? (afterRead is "auto" or "auto_visual" ? "auto" : null);
                AttachAfterRead(res, w, afterRead, afterCompact, closed: effect == "window_closed", visualMode: effectiveVisual);
            }
            return res;
        }
        finally
        {
            if (restoreFocus && activatedForeground) NativeInput.RestoreForeground(prevFg, prevCursor);
        }
    }
}

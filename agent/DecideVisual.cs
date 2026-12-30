using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

/// Platform-independent decisions for visual fallback, coordinate mapping, pointer/keyboard input,
/// and pixel-change verification. Unit-tested directly in tests/Kraft.Tests (no Win32, no UIA).
static class DecideVisual
{
    public const int DefaultVisualMaxDim = 1280;
    public const int DefaultVisualQuality = 80;

    /// Floating-point number of an argument, also given as invariant-culture text ("120.5"); null if invalid or non-finite.
    public static double? ArgDouble(JsonNode n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
        if (v.GetValueKind() == JsonValueKind.String && v.TryGetValue<string>(out var s))
            return double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed) ? parsed : null;
        return null;
    }

    /// Mode for visual screenshot attachment: null (omitted), "auto", "always", "never", or "invalid".
    public static string ParseVisualMode(string mode) =>
        string.IsNullOrEmpty(mode) ? null :
        mode.Trim().ToLowerInvariant() switch { "auto" => "auto", "always" => "always", "never" => "never", _ => "invalid" };

    /// Delivery mode for visual/input actions: "auto" (default), "background", "foreground", or null (invalid).
    public static string ParseDeliveryMode(string mode) =>
        string.IsNullOrEmpty(mode) ? "auto" :
        mode.Trim().ToLowerInvariant() switch { "auto" => "auto", "background" => "background", "foreground" => "foreground", _ => null };

    /// Coordinate frame for x/y without capture_id: "window" (default), "screen", or null (invalid).
    public static string ParseCoordsMode(string mode) =>
        string.IsNullOrEmpty(mode) ? "window" :
        mode.Trim().ToLowerInvariant() switch { "window" => "window", "screen" => "screen", _ => null };

    // ------------------------------------------------------------ Readability / visual fallback

    public record TreeNodeSummary(int Parent, string Role, string Name, bool HasInteractivePattern, bool HasValue);

    static readonly HashSet<string> ReadableInteractiveRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        "Button", "CheckBox", "RadioButton", "Edit", "ComboBox", "List", "ListItem", "DataItem",
        "Tree", "TreeItem", "Tab", "TabItem", "Hyperlink", "MenuItem", "Slider", "Spinner",
        "SplitButton", "DataGrid", "Table",
    };

    /// Whether a full-window UIA read exposed no readable client controls (excluding window chrome such as
    /// TitleBar buttons, ScrollBars, and the standard System menu bar). When true, visual fallback is appropriate.
    public static bool HasNoReadableControls(IReadOnlyList<TreeNodeSummary> nodes, bool webContentNone,
                                             bool uiaIncomplete, int nativeRows, out string reason)
    {
        if (webContentNone) { reason = "web_content_none"; return true; }
        if (nativeRows > 0) { reason = null; return false; }
        if (uiaIncomplete && (nodes == null || nodes.Count <= 1)) { reason = "uia_timeout"; return true; }
        if (nodes == null || nodes.Count <= 1) { reason = "no_readable_controls"; return true; }

        bool InWindowChrome(int idx)
        {
            int cur = idx;
            while (cur > 0 && cur < nodes.Count)
            {
                var n = nodes[cur];
                if (string.Equals(n.Role, "TitleBar", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(n.Role, "ScrollBar", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(n.Role, "MenuBar", StringComparison.OrdinalIgnoreCase)
                    && (string.IsNullOrWhiteSpace(n.Name) || string.Equals(n.Name.Trim(), "System", StringComparison.OrdinalIgnoreCase)))
                    return true;
                cur = n.Parent;
            }
            return false;
        }

        for (int i = 1; i < nodes.Count; i++)
        {
            if (InWindowChrome(i)) continue;
            var n = nodes[i];
            if (ReadableInteractiveRoles.Contains(n.Role ?? "") || n.HasInteractivePattern || n.HasValue)
            {
                reason = null;
                return false;
            }
            if (string.Equals(n.Role, "Text", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(n.Name))
            {
                reason = null;
                return false;
            }
        }
        reason = "no_readable_controls";
        return true;
    }

    // ------------------------------------------------------------ Action & delivery classification

    public static bool IsPointerAction(string action) =>
        action is "click" or "double_click" or "right_click" or "drag" or "scroll" or "move";

    public static bool IsDirectVisualAction(string action) =>
        action is "double_click" or "right_click" or "drag" or "scroll" or "move" or "key";

    public static bool CanFallbackToPoint(string action) =>
        action is "invoke" or "click" or "double_click" or "right_click" or "move" or "scroll" or "drag";

    /// Window classes whose UI framework ignores posted Win32 mouse messages when unfocused (Chromium, Electron,
    /// Firefox/Gecko, WPF, UWP): auto delivery goes directly to foreground SendInput instead of wasting a round.
    public static bool IsForegroundOnlyClass(string winClass) =>
        !string.IsNullOrEmpty(winClass) && (
            winClass.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase)
            || winClass.Equals("MozillaWindowClass", StringComparison.OrdinalIgnoreCase)
            || winClass.StartsWith("HwndWrapper[", StringComparison.OrdinalIgnoreCase)
            || winClass.Equals("ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase));

    /// Chooses the input delivery strategy: "background", "foreground", "background_then_foreground", or "unsupported".
    public static string ChooseDelivery(string requested, string action, string winClass, bool hasForeignChild,
                                        bool isForeground, bool hasModifiers)
    {
        if (requested == "foreground") return "foreground";
        bool bgAllowed = action is "click" or "double_click" or "right_click" or "move" or "scroll"
            || (action == "key" && !hasModifiers);
        if (requested == "background") return bgAllowed ? "background" : "unsupported";
        // auto
        if (isForeground || !bgAllowed || hasForeignChild || IsForegroundOnlyClass(winClass)) return "foreground";
        return "background_then_foreground";
    }

    // ------------------------------------------------------------ Coordinate resolution

    /// Stored geometry of a window capture, used to map image coordinates back to physical screen pixels.
    public record CaptureInfo(long Hwnd, int Left, int Top, int Width, int Height,
                              int WinLeft, int WinTop, double Scale, int ImgWidth, int ImgHeight);

    /// Resolves a caller point (x, y) into physical screen coordinates (sx, sy) strictly inside the allowed target window.
    public static bool ResolvePoint(double x, double y, string coords, double scale,
                                    int winLeft, int winTop, int winW, int winH,
                                    CaptureInfo cap, out int sx, out int sy, out string error)
    {
        sx = 0; sy = 0; error = null;
        if (!double.IsFinite(x) || !double.IsFinite(y)) { error = "coordinates must be finite numbers"; return false; }
        if (winW <= 0 || winH <= 0) { error = "target window has empty bounds"; return false; }
        if (cap != null)
        {
            if (cap.Scale <= 0 || cap.ImgWidth <= 0 || cap.ImgHeight <= 0) { error = "capture geometry is invalid"; return false; }
            if (x < 0 || y < 0 || x > cap.ImgWidth || y > cap.ImgHeight)
            {
                error = $"point ({x.ToString(CultureInfo.InvariantCulture)},{y.ToString(CultureInfo.InvariantCulture)}) lies outside capture image ({cap.ImgWidth}x{cap.ImgHeight})";
                return false;
            }
            double cx = x >= cap.ImgWidth ? cap.ImgWidth - 0.5 : x;
            double cy = y >= cap.ImgHeight ? cap.ImgHeight - 0.5 : y;
            double dx = (cap.Left - cap.WinLeft) + cx / cap.Scale;
            double dy = (cap.Top - cap.WinTop) + cy / cap.Scale;
            sx = (int)Math.Round(winLeft + dx);
            sy = (int)Math.Round(winTop + dy);
        }
        else if (coords == "screen")
        {
            sx = (int)Math.Round(x);
            sy = (int)Math.Round(y);
        }
        else
        {
            if (!double.IsFinite(scale) || scale <= 0) { error = "scale must be a positive number"; return false; }
            sx = (int)Math.Round(winLeft + x / scale);
            sy = (int)Math.Round(winTop + y / scale);
        }

        // Clamp exact bottom/right edge rounding by 1 px if the caller clicked right on the border of the capture
        if (sx == winLeft + winW) sx = winLeft + winW - 1;
        if (sy == winTop + winH) sy = winTop + winH - 1;

        if (sx < winLeft || sx >= winLeft + winW || sy < winTop || sy >= winTop + winH)
        {
            error = $"resolved screen point ({sx},{sy}) lies outside the target window [{winLeft},{winTop},{winW},{winH}]";
            return false;
        }
        return true;
    }

    /// Converts a physical screen pixel to SendInput virtual-desktop absolute coordinates [0..65535].
    public static (int absX, int absY) ToVirtualDesktop(int sx, int sy, int vx, int vy, int vw, int vh)
    {
        int ax = vw <= 1 ? 0 : (int)Math.Clamp(Math.Round((sx - vx) * 65535.0 / (vw - 1)), 0, 65535);
        int ay = vh <= 1 ? 0 : (int)Math.Clamp(Math.Round((sy - vy) * 65535.0 / (vh - 1)), 0, 65535);
        return (ax, ay);
    }

    /// Evenly spaced drag waypoints from (x1, y1) to (x2, y2), inclusive of the destination.
    public static List<(int x, int y)> DragPoints(int x1, int y1, int x2, int y2, int steps = 12)
    {
        int n = Math.Clamp(steps, 2, 60);
        var pts = new List<(int, int)>(n);
        for (int i = 1; i <= n; i++)
        {
            double t = (double)i / n;
            pts.Add(((int)Math.Round(x1 + (x2 - x1) * t), (int)Math.Round(y1 + (y2 - y1) * t)));
        }
        return pts;
    }

    // ------------------------------------------------------------ Key chord parsing

    public record KeySpec(ushort Vk, bool Extended, string Canonical);

    static readonly Dictionary<string, (ushort vk, bool ext, string canon)> ModMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = (0x11, false, "ctrl"), ["control"] = (0x11, false, "ctrl"),
        ["shift"] = (0x10, false, "shift"),
        ["alt"] = (0x12, false, "alt"),
        ["win"] = (0x5B, true, "win"), ["super"] = (0x5B, true, "win"), ["meta"] = (0x5B, true, "win"),
    };

    static readonly Dictionary<string, (ushort vk, bool ext, string canon)> KeyMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["return"] = (0x0D, false, "return"), ["enter"] = (0x0D, false, "return"),
        ["escape"] = (0x1B, false, "escape"), ["esc"] = (0x1B, false, "escape"),
        ["tab"] = (0x09, false, "tab"),
        ["space"] = (0x20, false, "space"), [" "] = (0x20, false, "space"),
        ["backspace"] = (0x08, false, "backspace"), ["bksp"] = (0x08, false, "backspace"),
        ["delete"] = (0x2E, true, "delete"), ["del"] = (0x2E, true, "delete"),
        ["insert"] = (0x2D, true, "insert"), ["ins"] = (0x2D, true, "insert"),
        ["home"] = (0x24, true, "home"),
        ["end"] = (0x23, true, "end"),
        ["pageup"] = (0x21, true, "pageup"), ["pgup"] = (0x21, true, "pageup"),
        ["pagedown"] = (0x22, true, "pagedown"), ["pgdn"] = (0x22, true, "pagedown"),
        ["left"] = (0x25, true, "left"),
        ["up"] = (0x26, true, "up"),
        ["right"] = (0x27, true, "right"),
        ["down"] = (0x28, true, "down"),
        ["printscreen"] = (0x2C, true, "printscreen"), ["prtsc"] = (0x2C, true, "printscreen"),
        ["pause"] = (0x13, false, "pause"),
        ["apps"] = (0x5D, true, "apps"), ["menu"] = (0x5D, true, "apps"),
        ["capslock"] = (0x14, false, "capslock"),
        ["plus"] = (0xBB, false, "plus"), ["equal"] = (0xBB, false, "equal"), ["="] = (0xBB, false, "equal"),
        ["minus"] = (0xBD, false, "minus"), ["-"] = (0xBD, false, "minus"),
        ["comma"] = (0xBC, false, "comma"), [","] = (0xBC, false, "comma"),
        ["period"] = (0xBE, false, "period"), ["."] = (0xBE, false, "period"),
        ["slash"] = (0xBF, false, "slash"), ["/"] = (0xBF, false, "slash"),
        ["backslash"] = (0xDC, false, "backslash"), ["\\"] = (0xDC, false, "backslash"),
        ["semicolon"] = (0xBA, false, "semicolon"), [";"] = (0xBA, false, "semicolon"),
        ["quote"] = (0xDE, false, "quote"), ["'"] = (0xDE, false, "quote"),
        ["bracketleft"] = (0xDB, false, "bracketleft"), ["["] = (0xDB, false, "bracketleft"),
        ["bracketright"] = (0xDD, false, "bracketright"), ["]"] = (0xDD, false, "bracketright"),
        ["grave"] = (0xC0, false, "grave"), ["`"] = (0xC0, false, "grave"),
    };

    /// Parses a key or chord from a string ("ctrl+shift+s", "return") or a JSON array (["ctrl", "s"]).
    public static bool ParseKeysArg(JsonNode node, out List<KeySpec> modifiers, out KeySpec mainKey, out string canonical, out string error)
    {
        modifiers = new(); mainKey = null; canonical = null; error = null;
        var tokens = new List<string>();
        if (node is JsonValue v && v.TryGetValue<string>(out var s))
        {
            if (string.IsNullOrWhiteSpace(s)) { error = "keys is empty"; return false; }
            // Keep literal "+" only when written as "plus" or alone ("+")
            if (s.Trim() == "+") tokens.Add("plus");
            else
            {
                foreach (var part in s.Split('+'))
                {
                    var p = part.Trim();
                    if (p.Length == 0) { error = "empty token in keys \"" + s + "\" (use \"plus\" for the + key)"; return false; }
                    tokens.Add(p);
                }
            }
        }
        else if (node is JsonArray arr)
        {
            if (arr.Count == 0 || arr.Count > 5) { error = "keys array must contain 1 to 5 entries"; return false; }
            foreach (var item in arr)
            {
                var p = (item as JsonValue)?.TryGetValue<string>(out var st) == true ? st.Trim() : null;
                if (string.IsNullOrEmpty(p)) { error = "keys array entries must be non-empty strings"; return false; }
                tokens.Add(p == "+" ? "plus" : p);
            }
        }
        else { error = "keys must be a string (e.g. \"ctrl+s\", \"return\") or a list of key names"; return false; }

        return ParseKeyTokens(tokens, out modifiers, out mainKey, out canonical, out error);
    }

    public static bool ParseKeyTokens(IReadOnlyList<string> tokens, out List<KeySpec> modifiers, out KeySpec mainKey, out string canonical, out string error)
    {
        modifiers = new(); mainKey = null; canonical = null; error = null;
        if (tokens == null || tokens.Count == 0 || tokens.Count > 5) { error = "keys must contain 1 to 5 tokens"; return false; }

        var seenMod = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            bool last = i == tokens.Count - 1;
            if (!last && ModMap.TryGetValue(tok, out var m))
            {
                if (seenMod.Add(m.canon)) modifiers.Add(new KeySpec(m.vk, m.ext, m.canon));
                continue;
            }
            if (!last)
            {
                error = $"unknown modifier \"{tok}\" before final key (modifiers: ctrl, shift, alt, win)";
                return false;
            }
            if (!TryMapSingleKey(tok, out mainKey))
            {
                error = $"unknown key \"{tok}\"";
                return false;
            }
        }

        if (mainKey == null) { error = "main key missing"; return false; }
        if (seenMod.Contains("ctrl") && seenMod.Contains("alt") && mainKey.Canonical == "delete")
        {
            error = "ctrl+alt+delete is blocked";
            return false;
        }
        canonical = modifiers.Count == 0 ? mainKey.Canonical : string.Join("+", modifiers.Select(m => m.Canonical).Append(mainKey.Canonical));
        return true;
    }

    static bool TryMapSingleKey(string tok, out KeySpec spec)
    {
        spec = null;
        if (KeyMap.TryGetValue(tok, out var k)) { spec = new KeySpec(k.vk, k.ext, k.canon); return true; }
        if (ModMap.TryGetValue(tok, out var m)) { spec = new KeySpec(m.vk, m.ext, m.canon); return true; }
        if (tok.Length == 1)
        {
            char c = tok[0];
            if (c is >= 'a' and <= 'z') { spec = new KeySpec((ushort)(c - 'a' + 0x41), false, c.ToString()); return true; }
            if (c is >= 'A' and <= 'Z') { spec = new KeySpec((ushort)c, false, char.ToLowerInvariant(c).ToString()); return true; }
            if (c is >= '0' and <= '9') { spec = new KeySpec((ushort)c, false, c.ToString()); return true; }
        }
        if (tok.Length is 2 or 3 && (tok[0] == 'f' || tok[0] == 'F')
            && int.TryParse(tok.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int fn)
            && fn is >= 1 and <= 24)
        {
            spec = new KeySpec((ushort)(0x6F + fn), false, "f" + fn);
            return true;
        }
        return false;
    }

    // ------------------------------------------------------------ Pixel diff verification

    public record PixelDiff(bool Changed, int ChangedPixels, int TotalPixels, double Percent, int[] Region);

    /// Compares two 24bpp RGB/BGR frames. A pixel counts as changed when any channel differs by more than threshold.
    /// Reports Changed when dimensions differ or at least minPixels pixels changed.
    public static PixelDiff ComparePixels(byte[] before, int bw, int bh, int bStride,
                                          byte[] after, int aw, int ah, int aStride,
                                          int threshold = 10, int minPixels = 8)
    {
        if (before == null || after == null || bw <= 0 || bh <= 0 || aw <= 0 || ah <= 0)
            return new PixelDiff(false, 0, 0, 0, null);
        int total = aw * ah;
        if (bw != aw || bh != ah)
            return new PixelDiff(true, total, total, 100.0, new[] { 0, 0, aw, ah });
        if (bStride < bw * 3 || aStride < aw * 3 || before.Length < bh * bStride || after.Length < ah * aStride)
            return new PixelDiff(false, 0, total, 0, null);

        int changed = 0;
        int minX = aw, minY = ah, maxX = -1, maxY = -1;
        for (int y = 0; y < bh; y++)
        {
            int bo = y * bStride;
            int ao = y * aStride;
            for (int x = 0; x < bw; x++)
            {
                int db = before[bo] - after[ao]; if (db < 0) db = -db;
                int dg = before[bo + 1] - after[ao + 1]; if (dg < 0) dg = -dg;
                int dr = before[bo + 2] - after[ao + 2]; if (dr < 0) dr = -dr;
                if (db > threshold || dg > threshold || dr > threshold)
                {
                    changed++;
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
                bo += 3;
                ao += 3;
            }
        }
        bool isChanged = changed >= Math.Max(1, minPixels);
        double pct = total > 0 ? Math.Round(100.0 * changed / total, 3) : 0;
        int[] region = isChanged && maxX >= minX && maxY >= minY ? new[] { minX, minY, maxX - minX + 1, maxY - minY + 1 } : null;
        return new PixelDiff(isChanged, changed, total, pct, region);
    }
}

using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Tests;

public class VisualFallbackTests
{
    [Fact]
    public void HasNoReadableControls_detects_empty_and_chrome_only_windows()
    {
        // Window with TitleBar + Minimize/Maximize/Close + System MenuBar + empty Pane
        var chromeOnly = new[]
        {
            new DecideVisual.TreeNodeSummary(-1, "Window", "Canvas App", false, false),
            new DecideVisual.TreeNodeSummary(0, "TitleBar", "", false, false),
            new DecideVisual.TreeNodeSummary(1, "MenuBar", "System", false, false),
            new DecideVisual.TreeNodeSummary(2, "MenuItem", "System", true, false),
            new DecideVisual.TreeNodeSummary(1, "Button", "Minimize", true, false),
            new DecideVisual.TreeNodeSummary(1, "Button", "Maximize", true, false),
            new DecideVisual.TreeNodeSummary(1, "Button", "Close", true, false),
            new DecideVisual.TreeNodeSummary(0, "Pane", "", false, false),
            new DecideVisual.TreeNodeSummary(7, "Custom", "", false, false),
            new DecideVisual.TreeNodeSummary(0, "ScrollBar", "Vertical", false, false),
            new DecideVisual.TreeNodeSummary(9, "Button", "Line down", true, false),
        };
        Assert.True(DecideVisual.HasNoReadableControls(chromeOnly, webContentNone: false, uiaIncomplete: false, nativeRows: 0, out var reason));
        Assert.Equal("no_readable_controls", reason);
    }

    [Fact]
    public void HasNoReadableControls_is_false_when_client_button_or_text_or_native_rows_exist()
    {
        var withButton = new[]
        {
            new DecideVisual.TreeNodeSummary(-1, "Window", "Dialog", false, false),
            new DecideVisual.TreeNodeSummary(0, "Button", "OK", true, false),
        };
        Assert.False(DecideVisual.HasNoReadableControls(withButton, false, false, 0, out var r1));
        Assert.Null(r1);

        var withText = new[]
        {
            new DecideVisual.TreeNodeSummary(-1, "Window", "Alert", false, false),
            new DecideVisual.TreeNodeSummary(0, "Text", "Operation completed", false, false),
        };
        Assert.False(DecideVisual.HasNoReadableControls(withText, false, false, 0, out _));

        // Native list rows alone count as readable content
        var onlyRoot = new[] { new DecideVisual.TreeNodeSummary(-1, "Window", "List", false, false) };
        Assert.False(DecideVisual.HasNoReadableControls(onlyRoot, false, false, nativeRows: 12, out _));
    }

    [Fact]
    public void HasNoReadableControls_reports_web_content_none_and_uia_timeout()
    {
        var withToolbar = new[]
        {
            new DecideVisual.TreeNodeSummary(-1, "Window", "Browser", false, false),
            new DecideVisual.TreeNodeSummary(0, "Button", "Back", true, false),
        };
        Assert.True(DecideVisual.HasNoReadableControls(withToolbar, webContentNone: true, uiaIncomplete: false, nativeRows: 0, out var rWeb));
        Assert.Equal("web_content_none", rWeb);

        var rootOnly = new[] { new DecideVisual.TreeNodeSummary(-1, "Window", "Slow", false, false) };
        Assert.True(DecideVisual.HasNoReadableControls(rootOnly, webContentNone: false, uiaIncomplete: true, nativeRows: 0, out var rTmo));
        Assert.Equal("uia_timeout", rTmo);
    }

    [Fact]
    public void ResolvePoint_maps_window_screen_scale_and_capture_id_accurately()
    {
        // Window coordinates (default)
        Assert.True(DecideVisual.ResolvePoint(100, 50, "window", 1.0, 200, 100, 800, 600, null, out int sx, out int sy, out var err));
        Assert.Null(err);
        Assert.Equal((300, 150), (sx, sy));

        // Scaled image coordinates without capture_id
        Assert.True(DecideVisual.ResolvePoint(50, 25, "window", 0.5, 200, 100, 800, 600, null, out sx, out sy, out _));
        Assert.Equal((300, 150), (sx, sy));

        // Screen coordinates strictly validated against the allowed window bounds
        Assert.True(DecideVisual.ResolvePoint(250, 150, "screen", 1.0, 200, 100, 800, 600, null, out sx, out sy, out _));
        Assert.Equal((250, 150), (sx, sy));
        Assert.False(DecideVisual.ResolvePoint(50, 50, "screen", 1.0, 200, 100, 800, 600, null, out _, out _, out var oob));
        Assert.Contains("outside the target window", oob);

        // capture_id with border trim (+8,+4), downscale (0.5), AND window moved from (200,100) to (400,300)
        var cap = new DecideVisual.CaptureInfo(123, Left: 208, Top: 104, Width: 784, Height: 592,
            WinLeft: 200, WinTop: 100, Scale: 0.5, ImgWidth: 392, ImgHeight: 296);
        Assert.True(DecideVisual.ResolvePoint(100, 50, "window", 1.0, 400, 300, 800, 600, cap, out sx, out sy, out _));
        // dx = 8 + 100/0.5 = 208 -> 400 + 208 = 608; dy = 4 + 50/0.5 = 104 -> 300 + 104 = 404
        Assert.Equal((608, 404), (sx, sy));

        // Out of capture bounds rejected
        Assert.False(DecideVisual.ResolvePoint(450, 50, "window", 1.0, 400, 300, 800, 600, cap, out _, out _, out var capOob));
        Assert.Contains("outside capture image", capOob);
    }

    [Fact]
    public void ToVirtualDesktop_handles_primary_and_negative_multimonitor_bounds()
    {
        Assert.Equal((0, 0), DecideVisual.ToVirtualDesktop(0, 0, 0, 0, 1920, 1080));
        Assert.Equal((65535, 65535), DecideVisual.ToVirtualDesktop(1919, 1079, 0, 0, 1920, 1080));
        // Dual monitors: left monitor at x=-1920..0, right at x=0..1920 (vw=3840)
        Assert.Equal((0, 0), DecideVisual.ToVirtualDesktop(-1920, 0, -1920, 0, 3840, 1080));
        Assert.Equal((65535, 65535), DecideVisual.ToVirtualDesktop(1919, 1079, -1920, 0, 3840, 1080));
    }

    [Fact]
    public void DragPoints_interpolates_and_reaches_destination()
    {
        var pts = DecideVisual.DragPoints(10, 20, 110, 220, steps: 5);
        Assert.Equal(5, pts.Count);
        Assert.Equal((30, 60), pts[0]);
        Assert.Equal((110, 220), pts[^1]);
    }

    [Fact]
    public void ParseKeysArg_handles_chords_arrays_aliases_and_blocks_ctrl_alt_del()
    {
        Assert.True(DecideVisual.ParseKeysArg(JsonValue.Create("Ctrl+Shift+P"), out var mods, out var main, out var canon, out var err));
        Assert.Null(err);
        Assert.Equal("ctrl+shift+p", canon);
        Assert.Equal(2, mods.Count);
        Assert.Equal((ushort)0x11, mods[0].Vk);
        Assert.Equal((ushort)0x10, mods[1].Vk);
        Assert.Equal((ushort)'P', main.Vk);

        Assert.True(DecideVisual.ParseKeysArg(new JsonArray("alt", "f4"), out mods, out main, out canon, out _));
        Assert.Equal("alt+f4", canon);
        Assert.Equal((ushort)0x73, main.Vk);

        Assert.True(DecideVisual.ParseKeysArg(JsonValue.Create("delete"), out mods, out main, out canon, out _));
        Assert.Empty(mods);
        Assert.Equal("delete", canon);
        Assert.True(main.Extended);

        Assert.False(DecideVisual.ParseKeysArg(JsonValue.Create("ctrl+alt+delete"), out _, out _, out _, out var cadErr));
        Assert.Contains("blocked", cadErr);

        Assert.False(DecideVisual.ParseKeysArg(JsonValue.Create("boguskey"), out _, out _, out _, out var badErr));
        Assert.Contains("unknown key", badErr);
    }

    [Fact]
    public void ChooseDelivery_respects_requested_mode_and_framework_classes()
    {
        Assert.Equal("foreground", DecideVisual.ChooseDelivery("foreground", "click", "Button", false, false, false));
        Assert.Equal("background", DecideVisual.ChooseDelivery("background", "click", "Button", false, false, false));
        Assert.Equal("unsupported", DecideVisual.ChooseDelivery("background", "drag", "Button", false, false, false));
        Assert.Equal("unsupported", DecideVisual.ChooseDelivery("background", "key", "Button", false, false, hasModifiers: true));
        Assert.Equal("background", DecideVisual.ChooseDelivery("background", "key", "Button", false, false, hasModifiers: false));

        // auto: classic Win32 in background tries background first; Chromium/WPF/foreground go straight to foreground
        Assert.Equal("background_then_foreground", DecideVisual.ChooseDelivery("auto", "click", "WindowsForms10.Window.8", false, isForeground: false, false));
        Assert.Equal("foreground", DecideVisual.ChooseDelivery("auto", "click", "Chrome_WidgetWin_1", false, isForeground: false, false));
        Assert.Equal("foreground", DecideVisual.ChooseDelivery("auto", "click", "HwndWrapper[App;;123]", false, isForeground: false, false));
        Assert.Equal("foreground", DecideVisual.ChooseDelivery("auto", "click", "Button", false, isForeground: true, false));
    }

    [Fact]
    public void ComparePixels_detects_real_change_ignores_noise_and_computes_region()
    {
        int w = 20, h = 20, stride = w * 3;
        var a = new byte[h * stride];
        var b = new byte[h * stride];
        // Identical
        var d0 = DecideVisual.ComparePixels(a, w, h, stride, b, w, h, stride);
        Assert.False(d0.Changed);
        Assert.Equal(0, d0.ChangedPixels);

        // Minor noise within threshold (<= 10)
        for (int i = 0; i < b.Length; i++) b[i] = 6;
        var dNoise = DecideVisual.ComparePixels(a, w, h, stride, b, w, h, stride);
        Assert.False(dNoise.Changed);

        // Paint a 4x3 rectangle at (5, 7) with large delta (12 pixels >= minPixels 8)
        for (int y = 7; y < 10; y++)
            for (int x = 5; x < 9; x++)
                b[y * stride + x * 3 + 2] = 200;
        var dRect = DecideVisual.ComparePixels(a, w, h, stride, b, w, h, stride);
        Assert.True(dRect.Changed);
        Assert.Equal(12, dRect.ChangedPixels);
        Assert.Equal(new[] { 5, 7, 4, 3 }, dRect.Region);
    }

    [Fact]
    public void ParseAfterRead_and_RecordText_cover_visual_modes_and_actions()
    {
        Assert.Equal("visual", Decide.ParseAfterRead("visual"));
        Assert.Equal("auto_visual", Decide.ParseAfterRead("auto_visual"));
        Assert.Equal("invalid", Decide.ParseAfterRead("bogus"));

        Assert.Equal("Click (120, 80)", RecordText.Caption("act", new JsonObject { ["action"] = "click", ["x"] = 120, ["y"] = 80 }, null, true));
        Assert.Equal("Double-click (120, 80)", RecordText.Caption("act", new JsonObject { ["action"] = "double_click", ["x"] = 120, ["y"] = 80 }, null, true));
        Assert.Equal("Right-click (120, 80)", RecordText.Caption("act", new JsonObject { ["action"] = "right_click", ["x"] = 120, ["y"] = 80 }, null, true));
        Assert.Equal("Drag (10, 20) to (100, 200)", RecordText.Caption("act", new JsonObject { ["action"] = "drag", ["x"] = 10, ["y"] = 20, ["to_x"] = 100, ["to_y"] = 200 }, null, true));
        Assert.Equal("Scroll down at (50, 60)", RecordText.Caption("act", new JsonObject { ["action"] = "scroll", ["x"] = 50, ["y"] = 60, ["delta"] = -3 }, null, true));
        Assert.Equal("Press keys \"ctrl+s\"", RecordText.Caption("act", new JsonObject { ["action"] = "key", ["keys"] = "ctrl+s" }, null, true));
        Assert.Equal("Type secret text into window", RecordText.Caption("act", new JsonObject { ["action"] = "type", ["text"] = "pw123", ["secret"] = true }, new JsonObject(), true));
    }
}

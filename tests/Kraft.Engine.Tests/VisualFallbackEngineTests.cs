using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Engine.Tests;

/// End-to-end visual fallback, coordinate pointer input, keyboard input, and pixel-diff verification
/// against a real owner-drawn canvas window (mode=canvas) on a real Windows desktop.
[Collection("desktop")]
public class VisualFallbackEngineTests
{
    readonly EngineSession s;

    public VisualFallbackEngineTests(EngineSession s) { this.s = s; }

    [Fact]
    public void ReadVisualAuto_falls_back_on_canvas_and_stays_uia_only_on_normal_window()
    {
        // Normal fixture has readable UIA controls: visual:"auto" must NOT attach a screenshot
        var normal = s.CallWithContent("read", new JsonObject
        {
            ["window"] = s.Window, ["compact"] = true, ["visual"] = "auto",
        }, out bool nErr, out var nContent);
        Assert.False(nErr, normal.ToJsonString());
        Assert.Null(normal["no_readable_controls"]);
        Assert.Null(normal["visual_fallback"]);
        Assert.DoesNotContain(nContent, p => (string)p["type"] == "image");

        // Canvas fixture exposes zero readable controls: visual:"auto" attaches a screenshot + capture_id in the same call
        using var canvas = FixtureApp.Start("Kraft Canvas Visual Test", mode: "canvas");
        var res = s.CallWithContent("read", new JsonObject
        {
            ["window"] = (long)canvas.Hwnd, ["compact"] = true, ["visual"] = "auto",
        }, out bool err, out var content);
        Assert.False(err, res.ToJsonString());
        Assert.True((bool?)res["no_readable_controls"] == true, res.ToJsonString());
        Assert.True((bool?)res["visual_fallback"] == true, res.ToJsonString());
        Assert.Equal("no_readable_controls", (string)res["visual_reason"]);
        Assert.Contains(content, p => (string)p["type"] == "image" && (string)p["mimeType"] == "image/jpeg");
        var shot = res["screenshot"] as JsonObject;
        Assert.NotNull(shot);
        Assert.False(string.IsNullOrEmpty((string)shot["capture_id"]));
        Assert.True((int)shot["width"] > 100 && (int)shot["height"] > 100);
    }

    [Fact]
    public void ActUiaFirst_falls_back_to_visual_click_verifies_pixels_and_returns_after_image()
    {
        using var canvas = FixtureApp.Start("Kraft Canvas Fallback Click", mode: "canvas");
        var readRes = s.Ok("read", new JsonObject { ["window"] = (long)canvas.Hwnd, ["visual"] = "auto" });
        var shot = (JsonObject)readRes["screenshot"];
        var cid = (string)shot["capture_id"];
        double scale = (double)shot["scale"];
        var rect = shot["rect"].AsArray();
        // Box is drawn at client (80..260, 80..170). Click its center relative to the capture image.
        var clientPt = new Native.POINT { X = 170, Y = 125 };
        Native.ClientToScreen(canvas.Hwnd, ref clientPt);
        double ix = (clientPt.X - (int)rect[0]) * scale;
        double iy = (clientPt.Y - (int)rect[1]) * scale;

        canvas.Mark();
        var actRes = s.CallWithContent("act", new JsonObject
        {
            ["window"] = (long)canvas.Hwnd,
            ["target"] = new JsonObject { ["name"] = "NonExistentButton" },
            ["x"] = ix, ["y"] = iy, ["capture_id"] = cid,
            ["action"] = "invoke",
            ["delivery"] = "foreground",
            ["after_read"] = "auto_visual",
            ["timeout_ms"] = 600,
        }, out bool err, out var content);

        Assert.False(err, actRes.ToJsonString());
        Assert.Equal("visual_point", (string)actRes["method_fallback"]);
        Assert.Equal("not_found", (string)actRes["method_fallback_reason"]);
        Assert.Equal("changed", (string)actRes["effect"]);
        Assert.True((bool?)actRes["verified"] == true);
        Assert.True((int)actRes["visual_change"]["pixels"] > 50, actRes.ToJsonString());
        Assert.Contains(content, p => (string)p["type"] == "image");
        canvas.WaitEvent("canvas:box_click", context: actRes.ToJsonString());
    }

    [Fact]
    public void VisualPointerAndKeyboardActions_work_and_verify_end_to_end()
    {
        using var canvas = FixtureApp.Start("Kraft Canvas Full Actions", mode: "canvas");
        long hw = (long)canvas.Hwnd;
        var readRes = s.Ok("read", new JsonObject { ["window"] = hw, ["visual"] = "auto" });
        var shot = (JsonObject)readRes["screenshot"];
        var cid = (string)shot["capture_id"];
        double scale = (double)shot["scale"];
        var rect = shot["rect"].AsArray();

        (double ix, double iy) ImgPt(int cx, int cy)
        {
            var pt = new Native.POINT { X = cx, Y = cy };
            Native.ClientToScreen(canvas.Hwnd, ref pt);
            return ((pt.X - (int)rect[0]) * scale, (pt.Y - (int)rect[1]) * scale);
        }

        // Right-click
        var (rx, ry) = ImgPt(320, 125);
        canvas.Mark();
        var rc = s.Ok("act", new JsonObject { ["window"] = hw, ["action"] = "right_click", ["x"] = rx, ["y"] = ry, ["capture_id"] = cid, ["delivery"] = "foreground" });
        Assert.Equal("changed", (string)rc["effect"]);
        canvas.WaitEvent("canvas:right_click", context: rc.ToJsonString());

        // Double-click
        var (dx, dy) = ImgPt(170, 125);
        canvas.Mark();
        var dbl = s.Ok("act", new JsonObject { ["window"] = hw, ["action"] = "double_click", ["x"] = dx, ["y"] = dy, ["capture_id"] = cid, ["delivery"] = "foreground" });
        Assert.Equal("changed", (string)dbl["effect"]);
        canvas.WaitEvent("canvas:double_click", context: dbl.ToJsonString());

        // Drag
        var (d1x, d1y) = ImgPt(120, 300);
        var (d2x, d2y) = ImgPt(340, 300);
        canvas.Mark();
        var dr = s.Ok("act", new JsonObject { ["window"] = hw, ["action"] = "drag", ["x"] = d1x, ["y"] = d1y, ["to_x"] = d2x, ["to_y"] = d2y, ["capture_id"] = cid, ["delivery"] = "foreground" });
        Assert.Equal("changed", (string)dr["effect"]);
        canvas.WaitEvent("canvas:drag", context: dr.ToJsonString());

        // Scroll
        canvas.Mark();
        var sc = s.Ok("act", new JsonObject { ["window"] = hw, ["action"] = "scroll", ["x"] = rx, ["y"] = ry, ["capture_id"] = cid, ["delta"] = -3, ["delivery"] = "foreground" });
        Assert.Equal("changed", (string)sc["effect"]);
        canvas.WaitEvent("canvas:scroll_down", context: sc.ToJsonString());

        // Key chord (Ctrl+K)
        canvas.Mark();
        var hk = s.Ok("act", new JsonObject { ["window"] = hw, ["action"] = "key", ["keys"] = "ctrl+k", ["delivery"] = "foreground" });
        Assert.Equal("changed", (string)hk["effect"]);
        canvas.WaitEvent("canvas:key:ctrl+k", context: hk.ToJsonString());

        // Batch: type text + press Enter + after_read:"visual" in one call
        canvas.Mark();
        var br = s.CallWithContent("batch", new JsonObject
        {
            ["window"] = hw,
            ["steps"] = new JsonArray(
                new JsonObject { ["tool"] = "act", ["args"] = new JsonObject { ["action"] = "type", ["text"] = "hi", ["delivery"] = "foreground" } },
                new JsonObject { ["tool"] = "act", ["args"] = new JsonObject { ["action"] = "key", ["keys"] = "return", ["delivery"] = "foreground" } }
            ),
            ["after_read"] = "visual",
        }, out bool bErr, out var bContent);
        Assert.False(bErr, br.ToJsonString());
        Assert.Equal(2, (int)br["completed"]);
        Assert.Contains(bContent, p => (string)p["type"] == "image");
        canvas.WaitEvent("canvas:enter:hi", context: br.ToJsonString());

        // Out-of-bounds screen click must be refused (never click outside allowed window)
        var bad = s.Call("act", new JsonObject
        {
            ["window"] = hw, ["action"] = "click", ["x"] = 0, ["y"] = 0, ["coords"] = "screen", ["delivery"] = "foreground",
        }, out bool oobErr);
        Assert.True(oobErr);
        Assert.Equal("bad_args", (string)bad["code"]);
    }
}

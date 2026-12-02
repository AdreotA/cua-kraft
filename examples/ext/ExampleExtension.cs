// Example extension for cua-kraft. Copy to agent/ext/ and rebuild to activate.
// Shows all three extension points: a tool, an act action and a capture filter, plus a config section.
using System.Drawing;
using System.Text.Json.Nodes;

namespace Kraft;

/// Tool "ext_info": lists loaded extensions and the merged "example" config sections.
sealed class ExampleInfoTool : IKraftTool
{
    public string Name => "ext_info";
    public JsonObject Schema => new()
    {
        ["name"] = Name,
        ["description"] = "Example extension: loaded extensions and the config section 'example'.",
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() },
    };
    public JsonObject Run(JsonObject args) => new()
    {
        ["extensions"] = Extensions.Summary(),
        ["example"] = new JsonArray(Config.Sections("example")
            .Select(s => (JsonNode)new JsonObject { ["file"] = s.file, ["value"] = s.value.DeepClone() }).ToArray()),
    };
}

/// act action "read_name": reads the element name; no state change, so the result is effect "already".
sealed class ExampleReadName : IActAction
{
    public string Name => "read_name";
    public bool NeedsEnabled => false;
    public string Run(ActContext c)
    {
        c.Result["name"] = c.Element.CurrentName;
        return "none";
    }
}

/// Capture filter: if any config file sets "example": {"mark": true}, paint an 8x8 black square at the top left
/// and report it. A real redaction filter would fill element rectangles instead (see CUSTOMIZING.md).
sealed class ExampleMark : ICaptureFilter
{
    public int Order => 100;
    public void Apply(CaptureContext c)
    {
        if (!Config.Sections("example").Any(s => s.value?["mark"]?.GetValue<bool>() == true)) return;
        using (var g = Graphics.FromImage(c.Image)) g.FillRectangle(Brushes.Black, 0, 0, 8, 8);
        c.Result["example_marked"] = new JsonArray(c.Rect.Left, c.Rect.Top, 8, 8);
    }
}

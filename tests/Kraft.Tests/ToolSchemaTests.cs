using System.Text;
using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Tests;

/// The core tools/list payload goes to the model on every turn: keep it small, but complete.
public class ToolSchemaTests
{
    static readonly string[] Names = { "windows", "read", "find", "act", "menu", "wait", "batch", "verify", "close", "launch", "kill", "record", "screenshot" };

    static JsonArray List() => Tools.CoreList();

    [Fact]
    public void Core_schema_stays_under_12_kb()
    {
        // same encoder as the server's responses
        var opt = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var bytes = Encoding.UTF8.GetByteCount(new JsonObject { ["tools"] = List() }.ToJsonString(opt));
        Assert.True(bytes < 12000, "tools/list is " + bytes + " bytes");
    }

    [Fact]
    public void Every_core_tool_is_listed_once_with_an_object_schema()
    {
        var names = List().Select(t => (string)t["name"]).ToArray();
        Assert.Equal(Names, names);
        foreach (var t in List())
        {
            Assert.False(string.IsNullOrWhiteSpace((string)t["description"]));
            Assert.Equal("object", (string)t["inputSchema"]["type"]);
            Assert.IsType<JsonObject>(t["inputSchema"]["properties"]);
        }
    }

    [Fact]
    public void Required_fields_exist_and_empty_lists_are_omitted()
    {
        foreach (var t in List())
        {
            var schema = (JsonObject)t["inputSchema"];
            if (schema["required"] is not JsonArray req) continue;
            Assert.NotEmpty(req);
            var props = (JsonObject)schema["properties"];
            foreach (var r in req) Assert.True(props.ContainsKey((string)r), t["name"] + ": " + r);
        }
    }

    [Fact]
    public void Act_lists_every_action_and_effect()
    {
        var act = List().First(t => (string)t["name"] == "act");
        var actions = ((JsonArray)act["inputSchema"]["properties"]["action"]["enum"]).Select(a => (string)a).ToArray();
        Assert.Equal(new[] {
            "invoke", "click", "double_click", "right_click", "drag", "scroll", "move", "key",
            "toggle", "set_toggle", "expand", "collapse", "select", "set_value", "type", "nudge", "focus", "scroll_into_view",
        }, actions);
        var desc = (string)act["description"];
        foreach (var w in new[] { "changed", "window_opened", "window_closed", "unchanged", "already", "value_set", "unverifiable", "clipboard_changed",
                     "dialog_opened", "reacted", "foreground_changed", "hidden_opened", "pending_call", "blocked", "app_hung", "ambiguous_within", "not_found" })
            Assert.Contains(w, desc);
    }

    [Fact]
    public void Defaults_and_limits_are_machine_readable()
    {
        JsonNode P(string tool, string prop) => List().First(t => (string)t["name"] == tool)["inputSchema"]["properties"][prop];
        Assert.Equal(4000, (int)P("read", "timeout_ms")["default"]);
        Assert.Equal(60000, (int)P("read", "timeout_ms")["maximum"]);   // read with collect allows 60000
        Assert.Equal(10000, (int)P("act", "timeout_ms")["default"]);
        Assert.Equal(120000, (int)P("act", "timeout_ms")["maximum"]);
        Assert.Equal(2500, (int)P("act", "verify_ms")["default"]);
        Assert.True((bool)P("batch", "stop_on_error")["default"]);
    }
}

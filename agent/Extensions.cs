using System.Drawing;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Extension points of the core (see CUSTOMIZING.md and docs/CONTRIBUTING.md).
// New features go into their own file under agent/ext/ and are discovered at start-up via reflection.
// Uia, Capture, Wins and Native are "partial": an extension may use their helpers via "static partial class Uia { ... }"
// without changing the core files. It reads its settings via Config.Sections("<section>").

/// Custom tool. The name must not shadow a core tool or another extension (otherwise it is discarded at start-up).
interface IKraftTool
{
    string Name { get; }
    /// MCP tool entry: {name, description, inputSchema}
    JsonObject Schema { get; }
    /// Time budget in ms; after that the server answers with timeout (the worker thread is abandoned).
    int Budget(JsonObject args) => 10000;
    /// Runs on an MTA worker thread. Errors as ToolError(code, text). An image as res["_image"] = {mimeType, data}.
    JsonObject Run(JsonObject args);
}

/// Additional act action (e.g. "add_to_selection"). Runs after the window check and target lookup; the core does the
/// check afterwards (effect) based on ActContext.Want or the window list.
interface IActAction
{
    string Name { get; }
    /// Target element must be enabled (default: yes).
    bool NeedsEnabled => true;
    /// Performs the action and returns the method for the result (e.g. "SelectionItem.AddToSelection").
    /// "none" means: the state was already correct (effect already).
    string Run(ActContext c);
}

#pragma warning disable CS0649   // Want/Unverifiable are set only by extensions
sealed class ActContext
{
    public Win Window;
    public IUIAutomationElement Element;
    public string Role;
    public JsonObject Args;
    /// Extra fields for the result (e.g. unchanged_reason, value_check)
    public JsonObject Result;
    /// Effect check: true = reached, false = not yet, null = unknown. Without Want the core compares windows.
    public Func<bool?> Want;
    /// Effect cannot be checked (e.g. secret value): effect unverifiable
    public bool Unverifiable;
}
#pragma warning restore CS0649

/// Processes a finished image before scaling and encoding (e.g. redaction). If the filter throws, the caller gets
/// the error instead of an image (fail closed).
interface ICaptureFilter
{
    /// Order, smaller first
    int Order => 0;
    void Apply(CaptureContext c);
}

sealed class CaptureContext
{
    /// Image at full resolution (before max_dim); may be painted on
    public Bitmap Image;
    /// Window (null for desktop:true)
    public Win Window;
    /// Screen rectangle of the image in physical pixels (image pixel 0,0 = Rect.Left, Rect.Top)
    public Native.RECT Rect;
    /// Image pixels per screen pixel (before max_dim)
    public double Scale = 1.0;
    public JsonObject Args;
    /// Result object of the response; filters add their own fields (e.g. "redacted")
    public JsonObject Result;
}

static class Extensions
{
    public static readonly Dictionary<string, IKraftTool> Tools = new();
    public static readonly Dictionary<string, IActAction> Actions = new();
    public static readonly List<ICaptureFilter> CaptureFilters = new();

    /// Once at start-up (Server.Run): find and instantiate all implementations in the program.
    public static void Load(ISet<string> coreTools, ISet<string> coreActions)
    {
        foreach (var t in typeof(Extensions).Assembly.GetTypes().Where(t => !t.IsAbstract && !t.IsInterface && t.GetConstructor(Type.EmptyTypes) != null)
                                                                .OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            try
            {
                if (typeof(IKraftTool).IsAssignableFrom(t))
                {
                    var x = (IKraftTool)Activator.CreateInstance(t);
                    if (coreTools.Contains(x.Name) || !Tools.TryAdd(x.Name, x)) Log.Write("Extension " + t.Name + ": tool " + x.Name + " already taken, discarded");
                }
                if (typeof(IActAction).IsAssignableFrom(t))
                {
                    var x = (IActAction)Activator.CreateInstance(t);
                    if (coreActions.Contains(x.Name) || !Actions.TryAdd(x.Name, x)) Log.Write("Extension " + t.Name + ": act " + x.Name + " already taken, discarded");
                }
                if (typeof(ICaptureFilter).IsAssignableFrom(t)) CaptureFilters.Add((ICaptureFilter)Activator.CreateInstance(t));
            }
            catch (Exception e) { Log.Write("Extension " + t.Name + " cannot be loaded: " + e.Message); throw; }
        }
        CaptureFilters.Sort((a, b) => a.Order.CompareTo(b.Order));
    }

    public static string Summary() =>
        "tools=[" + string.Join(",", Tools.Keys) + "] act=[" + string.Join(",", Actions.Keys) + "] capture_filters=[" +
        string.Join(",", CaptureFilters.Select(f => f.GetType().Name)) + "]";
}

using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Tool: verify (part of the static partial class Uia, see Uia.cs). Reads only, never operates anything.
static partial class Uia
{
    const int VerifyMaxChecks = 50;

    class VCheck
    {
        public string Kind, Expected;
        public JsonNode Element;            // selector of element checks
        public JsonObject Filter;           // window_open / window_closed
        public JsonNode ExpectedJson;       // as the caller wrote it, for the result
    }

    static bool IsFlagKind(string k) => k is "exists" or "enabled" or "selected" or "focused";

    static ToolError BadCheck(int i, string msg) => new("bad_args", "checks[" + i + "]: " + msg);

    static List<VCheck> ParseChecks(JsonObject a)
    {
        if (a["checks"] is not JsonArray arr || arr.Count == 0)
            throw new ToolError("bad_args", "checks missing: a list of conditions, e.g. [{\"element\":{\"name\":\"OK\"},\"enabled\":true}]");
        if (arr.Count > VerifyMaxChecks) throw new ToolError("bad_args", "at most " + VerifyMaxChecks + " checks per call");
        var list = new List<VCheck>();
        for (int i = 0; i < arr.Count; i++)
        {
            var o = arr[i] as JsonObject ?? throw BadCheck(i, "must be an object");
            var kinds = Decide.CheckKinds.Where(k => o[k] != null).ToList();
            if (kinds.Count != 1)
                throw BadCheck(i, "exactly one condition of " + string.Join("|", Decide.CheckKinds) + " (got " + kinds.Count + ")");
            var kind = kinds[0];
            var c = new VCheck { Kind = kind, ExpectedJson = o[kind]?.DeepClone() };
            if (kind is "window_open" or "window_closed")
            {
                c.Filter = o[kind] as JsonObject;
                c.Filter?.CheckWindow();
                if (c.Filter == null || !new[] { "title", "title_contains", "process" }.Any(k => c.Filter.Str(k) != null))
                    throw BadCheck(i, kind + " needs {title|title_contains|process}");
                c.Expected = kind == "window_open" ? "open" : "closed";
                c.ExpectedJson = c.Filter.DeepClone();
            }
            else
            {
                c.Element = o["element"] ?? throw BadCheck(i, "element missing");
                (c.Element as JsonObject)?.CheckElement();
                if (IsFlagKind(kind))
                {
                    if (Decide.ArgBool(o[kind]) is not bool b) throw BadCheck(i, kind + " must be true or false");
                    c.Expected = b ? "true" : "false";
                }
                else
                {
                    if (o[kind] is not JsonValue sv || !sv.TryGetValue<string>(out var s)) throw BadCheck(i, kind + " must be a string");
                    if (kind == "toggle" && s != "on" && s != "off" && s != "mixed") throw BadCheck(i, "toggle must be on, off or mixed");
                    c.Expected = s;
                }
            }
            list.Add(c);
        }
        return list;
    }

    static Decide.CheckActual ActualOf(IUIAutomationElement e) => new(
        true, IsSecret(e), S(e, P_Name),
        B(e, P_HasValue) ? S(e, P_Value) : null,
        Enabled(e),
        B(e, P_HasToggle) ? I(e, P_Toggle) switch { 0 => "off", 1 => "on", 2 => "mixed", _ => null } : null,
        B(e, P_HasSelItem) ? (bool?)B(e, P_Selected) : null,
        Get(e, P_Focus) is bool f ? (bool?)f : null);

    /// What the element of a check looks like now. special: the question cannot be answered (ambiguous, search cut off).
    static (Decide.CheckActual actual, string special) LookupForCheck(Win w, JsonNode sel, Deadline dl,
        (List<(IUIAutomationElement e, int depth)> found, string trunc)? pre = null)
    {
        bool isRef = IsRefSelector(sel);
        int index = (sel as JsonObject)?.Int("index", -1) ?? -1;
        List<(IUIAutomationElement e, int depth)> found;
        string trunc;
        if (pre != null) { found = pre.Value.found; trunc = pre.Value.trunc; }
        else
        {
            try { found = Search(w, sel, dl, index >= 0 ? index + 1 : 2, out trunc); }
            catch (ToolError te) when (te.Code is "not_found" or "stale_ref")
            {
                if (te.Extra?["unconfirmed"] != null) return (null, "search_truncated");
                if (te.Extra?["native_row_only"] == null) return (Missing(), null);
                found = new();   // row only natively: NativeRow below
                trunc = null;
            }
            catch (ToolError te) when (te.Code is "ambiguous_within" or "ambiguous_target") { return (null, "ambiguous_target"); }
            catch (COMException ex) { throw Com(ex, "verify"); }
        }
        if (index >= 0) { if (found.Count > index) return (ActualOf(isRef ? found[index].e : Cached(found[index].e)), null); }
        else if (found.Count == 1) return (ActualOf(isRef ? found[0].e : Cached(found[0].e)), null);
        else if (found.Count > 1) return (null, "ambiguous_target");
        try
        {
            if (NativeRow(w, sel) is { } nr)
                return (new Decide.CheckActual(true, false, nr.name, null, true, null,
                    Native.ListViewSelected(nr.lv, 5000).Contains(nr.idx), null), null);
        }
        catch (ToolError te) when (te.Code == "ambiguous_target") { return (null, "ambiguous_target"); }
        if (trunc != null) return (null, "search_truncated");
        return (Missing(), null);
    }

    static Decide.CheckActual Missing() => new(false, false, null, null, null, null, null, null);

    static int CountWindows(List<Win> all, JsonObject f)
    {
        var title = f.Str("title"); var tc = f.Str("title_contains"); var proc = f.Str("process");
        return all.Count(x => !x.IsMenu
            && (proc == null || string.Equals(x.Proc, proc, StringComparison.OrdinalIgnoreCase))
            && (title == null || Wins.Norm(x.Title) == Wins.Norm(title))
            && (tc == null || x.Title.Contains(tc, StringComparison.OrdinalIgnoreCase))
            && x.Allowed);
    }

    static JsonNode Typed(string kind, string s)
    {
        if (s == null) return null;
        if (IsFlagKind(kind) && (s == "true" || s == "false")) return s == "true";
        return s;
    }

    public static JsonObject VerifyChecks(JsonObject a)
    {
        var checks = ParseChecks(a);
        int waitMs = Math.Clamp(a.Int("wait_ms", 0), 0, 30000);
        var wait = new Deadline(waitMs);
        var hard = new Deadline(waitMs + 12000);
        bool needWin = checks.Any(c => c.Element != null);
        bool needWinList = checks.Any(c => c.Filter != null);
        if (needWin && a["window"] == null) throw new ToolError("bad_args", "window missing (needed for checks on elements)");
        Win w = null;
        var outcomes = new Decide.CheckOutcome[checks.Count];
        int polls = 0;
        using var evh = new WinEvents.Holder();   // with wait_ms: wake on window events and on object events of the program
        while (true)
        {
            polls++;
            string winErr = null;
            w = null;
            if (needWin)
            {
                try { w = Wins.Resolve(a["window"]); Guard(w); }
                catch (ToolError te) when (te.Code == "window_not_found") { winErr = "window_not_found"; }
                if (w != null && waitMs > 0) evh.Follow(w.Pid);
            }
            List<Win> allWins = needWinList ? Wins.All() : null;
            // Batch multiple independent element selectors on w into a single UIA walk instead of N walks.
            Dictionary<string, (List<(IUIAutomationElement e, int depth)> found, string trunc)> batched = null;
            if (w != null && !hard.Over)
            {
                var queries = new List<(string key, JsonObject sel, int need)>();
                var seenKeys = new HashSet<string>();
                foreach (var c in checks)
                {
                    if (c.Element == null || !CanBatchSearch(c.Element)) continue;
                    var k = c.Element.ToJsonString();
                    if (!seenKeys.Add(k)) continue;
                    var so = (JsonObject)c.Element;
                    int idx = so.Int("index", -1);
                    queries.Add((k, so, idx >= 0 ? idx + 1 : 2));
                }
                if (queries.Count >= 2)
                {
                    try { batched = MultiSearch(w, queries, new Deadline(Math.Min(4000, Math.Max(1500, (int)hard.Left)))); }
                    catch (COMException ex) { throw Com(ex, "verify"); }
                }
            }
            var memo = new Dictionary<string, (Decide.CheckActual actual, string special)>();
            for (int i = 0; i < checks.Count; i++)
            {
                var c = checks[i];
                if (c.Filter != null) { outcomes[i] = Decide.EvalWindowCheck(c.Kind == "window_open", CountWindows(allWins, c.Filter)); continue; }
                if (winErr != null)
                {
                    // the whole window is gone, and with it every element
                    outcomes[i] = c.Kind == "exists" ? Decide.EvalCheck("exists", c.Expected, Missing()) : new(false, null, c.Expected, winErr);
                    continue;
                }
                if (hard.Over) { outcomes[i] = new(false, null, c.Expected, "timeout"); continue; }
                var key = c.Element.ToJsonString();
                if (!memo.TryGetValue(key, out var look))
                {
                    memo[key] = look = batched != null && batched.TryGetValue(key, out var b)
                        ? LookupForCheck(w, c.Element, new Deadline(2500), b)
                        : LookupForCheck(w, c.Element, new Deadline(2500));
                }
                outcomes[i] = look.special != null ? new(false, null, c.Expected, look.special) : Decide.EvalCheck(c.Kind, c.Expected, look.actual);
            }
            if (outcomes.All(o => o.Ok) || wait.Over || hard.Over) break;
            WinEvents.Sleep((int)Math.Min(Decide.WaitPollMs(wait.Ms), Math.Max(1, wait.Left)));
        }
        var arr = new JsonArray();
        for (int i = 0; i < checks.Count; i++)
        {
            var c = checks[i];
            var o = outcomes[i];
            var item = new JsonObject { ["index"] = i, ["check"] = c.Kind, ["ok"] = o.Ok };
            if (c.Filter != null) item["actual"] = o.Actual != null ? JsonValue.Create(int.Parse(o.Actual)) : null;
            else item["actual"] = Typed(c.Kind, o.Actual);
            // a secret field's value is never echoed, not even the caller's own guess
            item["expected"] = o.Reason == "secret_field" ? null : c.ExpectedJson?.DeepClone();
            if (o.Reason != null) item["reason"] = o.Reason;
            arr.Add(item);
        }
        int failed = outcomes.Count(o => !o.Ok);
        var res = new JsonObject { ["ok"] = failed == 0, ["failed"] = failed, ["checks"] = arr, ["waited_ms"] = wait.Ms, ["polls"] = polls };
        if (w != null) res["window"] = w.ToJson();
        return res;
    }
}

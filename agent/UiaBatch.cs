using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Kraft;

// Server-side batch execution and after_read attachment (part of static partial class Uia, see Uia.cs).
static partial class Uia
{
    /// Attaches a post-action read ("after") to a tool result, or "windows_after" when the window closed.
    /// Never fails the already completed action: a read error is recorded in "after_error".
    public static void AttachAfterRead(JsonObject res, Win origWin, string mode, bool compact,
                                       bool isNewWindow = false, bool closed = false, long? openedHwndHint = null)
    {
        if (string.IsNullOrEmpty(mode) || res == null) return;
        long? targetHwnd = null;
        bool newWin = isNewWindow;
        if (res["opened"] is JsonArray oa && oa.Count > 0 && oa[0]?["hwnd"] is JsonValue ohv && ohv.TryGetValue<long>(out var oh))
        {
            targetHwnd = oh;
            newWin = true;
        }
        else if (openedHwndHint != null && (closed || origWin == null || !Native.IsWindow(origWin.H)))
        {
            targetHwnd = openedHwndHint.Value;
            newWin = true;
        }
        else if (closed || res.Str("effect") == "window_closed" || (origWin != null && !Native.IsWindow(origWin.H)))
        {
            try
            {
                var all = Wins.All().Where(x => x.Allowed && !x.IsMenu).ToList();
                var same = origWin != null ? all.Where(x => x.Pid == origWin.Pid).ToList() : all;
                res["windows_after"] = Wins.Listing(same.Count > 0 ? same : all, 10);
            }
            catch (Exception ex) { res["after_error"] = ex.Message; }
            return;
        }
        else if (origWin != null)
        {
            targetHwnd = (long)origWin.H;
        }
        else if (res["window"]?["hwnd"] is JsonValue whv && whv.TryGetValue<long>(out var wh))
        {
            targetHwnd = wh;
        }
        if (targetHwnd == null) return;
        try
        {
            bool useCompact = compact || mode == "compact";
            var ra = new JsonObject { ["window"] = targetHwnd.Value };
            if (useCompact) ra["compact"] = true;
            if (!newWin && mode == "diff") ra["since"] = "latest";
            else if (!newWin && mode == "auto") { ra["since"] = "latest"; ra["_auto_full"] = true; }
            var r = Read(ra);
            // avoid noisy hint when auto fell back to a full read because no snapshot existed yet
            if (mode == "auto" && r["tree"] != null && r.Str("hint") is string h && h.StartsWith("since ignored, full read:"))
                r.Remove("hint");
            res["after"] = r;
        }
        catch (Exception ex) { res["after_error"] = ex.Message; }
    }

    // ------------------------------------------------------------ Tool: batch

    /// Executes a sequence of core kraft tools locally in one RPC call, without per-step SSH or LLM roundtrips.
    /// Each step runs through Recorder.Wrap so active recordings keep individual before/after screenshots.
    public static JsonObject Batch(JsonObject a)
    {
        var steps = a["steps"] as JsonArray ?? throw new ToolError("bad_args", "steps missing (must be a non-empty list of {tool, args})");
        if (steps.Count == 0 || steps.Count > 50) throw new ToolError("bad_args", "steps must contain 1 to 50 entries");
        var afterRead = Decide.ParseAfterRead(a.Str("after_read"));
        if (afterRead == "invalid") throw new ToolError("bad_args", "after_read: auto | diff | tree | compact");
        bool compact = a.Bool("compact", false);
        bool stopOnError = a.Bool("stop_on_error", true);
        bool batchFast = a.Bool("fast", false);
        // verify for every act step that does not set its own (e.g. none or fast for a run of deliberate clicks)
        string batchVerify = a["verify"] == null ? null
            : Decide.ParseVerifyArg(a.Str("verify"), a["verify"] is JsonValue bvv && bvv.TryGetValue<bool>(out var bvb) ? bvb : null)
              ?? throw new ToolError("bad_args", "verify: full | fast | events | none (or true = full, false = none)");
        bool followWindow = a.Bool("follow_window", true);
        bool reuseTargets = a.Bool("reuse_targets", true);

        var parsed = new List<(string tool, JsonObject args)>(steps.Count);
        int lastAct = -1;
        for (int i = 0; i < steps.Count; i++)
        {
            var st = steps[i] as JsonObject ?? throw new ToolError("bad_args", "steps[" + i + "] must be an object");
            var tool = st.Str("tool");
            if (string.IsNullOrEmpty(tool)) throw new ToolError("bad_args", "steps[" + i + "].tool missing");
            if (!Decide.BatchAllowedTools.Contains(tool))
                throw new ToolError("bad_args", "steps[" + i + "]: tool '" + tool + "' is not allowed in batch (allowed: " +
                    string.Join(", ", Decide.BatchAllowedTools.OrderBy(x => x)) + ")");
            if (st["args"] != null && st["args"] is not JsonObject)
                throw new ToolError("bad_args", "steps[" + i + "].args must be an object");
            if (tool == "act") lastAct = i;
            parsed.Add((tool, (st["args"] as JsonObject)?.DeepClone() as JsonObject ?? new JsonObject()));
        }

        var t0 = Stopwatch.StartNew();
        var outerTargets = batchTargets;
        batchTargets = reuseTargets ? new() : null;
        try
        {
        var defaultWin = a["window"]?.DeepClone();
        long? lastOpenedHwnd = null;
        JsonNode lastWinSpec = null;
        bool lastClosed = false;
        var results = new JsonArray();
        int completed = 0;
        int failedStep = -1;
        string failCode = null, failMsg = null;

        for (int i = 0; i < parsed.Count; i++)
        {
            var (tool, stepArgs) = parsed[i];
            bool usedDefaultWin = false;
            if (stepArgs["window"] is JsonValue wv && wv.TryGetValue<string>(out var ws) && string.Equals(ws, "opened", StringComparison.OrdinalIgnoreCase))
            {
                if (lastOpenedHwnd == null && lastWinSpec != null)
                {
                    // A fast click may have returned "changed" right as the owner became disabled and its modal dialog appeared.
                    Win lw = null;
                    try { lw = Wins.Resolve(lastWinSpec); } catch (ToolError) { }
                    var blk = lw != null ? Blocking(lw, ownedToo: true) : null;
                    if (blk != null && blk.Count > 0 && blk[0]?["hwnd"] is JsonValue bhv && bhv.TryGetValue<long>(out var bh))
                        lastOpenedHwnd = bh;
                }
                if (lastOpenedHwnd == null)
                {
                    failCode = "window_not_found";
                    failMsg = "step " + i + " (" + tool + "): window \"opened\" requested, but no earlier step opened a window";
                    failedStep = i;
                    results.Add(new JsonObject { ["step"] = i, ["tool"] = tool, ["ok"] = false, ["code"] = failCode, ["error"] = failMsg });
                    if (stopOnError) break;
                    continue;
                }
                stepArgs["window"] = lastOpenedHwnd.Value;
            }
            else if (stepArgs["window"] == null && Decide.BatchWindowTools.Contains(tool) && defaultWin != null)
            {
                stepArgs["window"] = defaultWin.DeepClone();
                usedDefaultWin = true;
            }

            bool nextUsesOpened = i + 1 < parsed.Count && parsed[i + 1].args["window"] is JsonValue nwv
                && nwv.TryGetValue<string>(out var nws) && string.Equals(nws, "opened", StringComparison.OrdinalIgnoreCase);
            if (batchVerify != null && tool == "act" && stepArgs["verify"] == null)
                stepArgs["verify"] = batchVerify;
            else if (Decide.BatchStepVerify(tool, batchFast, i, lastAct, stepArgs["verify"] != null, nextUsesOpened, stepArgs.Str("action")) is string vm)
            {
                stepArgs["verify"] = vm;
                stepArgs["_auto_fast"] = true;   // implied by fast:true, not chosen: no quiet exit (see Decide.QuietAllowed)
            }

            var stepT = Stopwatch.StartNew();
            if (batchTargets != null && tool == "act") ResolveAhead(parsed, i, defaultWin);
            JsonObject stepRes = null;
            ToolError stepErr = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                stepErr = null;
                try
                {
                    stepRes = Recorder.Wrap(tool, stepArgs, () => Tools.Run(tool, stepArgs));
                    break;
                }
                catch (ToolError te)
                {
                    // Wizard replaced its window with a new HWND between steps: follow it once automatically.
                    if (attempt == 0 && followWindow && te.Code == "window_not_found" && tool != "close"
                        && te.Extra?["replaced_by"] is JsonArray ra && ra.Count == 1
                        && ra[0] is JsonValue rhv && rhv.TryGetValue<long>(out var repHwnd))
                    {
                        stepArgs["window"] = repHwnd;
                        if (usedDefaultWin) defaultWin = repHwnd;
                        continue;
                    }
                    stepErr = te;
                    break;
                }
                catch (COMException ce)
                {
                    stepErr = FromCom(ce, tool);
                    break;
                }
            }

            if (stepErr != null)
            {
                batchTargets?.Clear();
                var errEntry = new JsonObject
                {
                    ["step"] = i, ["tool"] = tool, ["ok"] = false, ["code"] = stepErr.Code, ["error"] = stepErr.Message,
                    ["ms"] = stepT.ElapsedMilliseconds,
                };
                if (stepErr.Extra != null) errEntry["details"] = stepErr.Extra.DeepClone();
                results.Add(errEntry);
                if (failedStep < 0) { failedStep = i; failCode = stepErr.Code; failMsg = "step " + i + " (" + tool + "): " + stepErr.Message; }
                if (stopOnError) break;
                continue;
            }

            if (batchTargets != null && !Decide.BatchKeepsTargets(tool, stepRes.Str("effect"))) batchTargets.Clear();
            // Track window handle/selector across steps lazily (avoids extra Wins.Resolve/All calls between steps).
            lastClosed = stepRes.Str("effect") == "window_closed";
            if (stepRes["opened"] is JsonArray oa && oa.Count > 0 && oa[0]?["hwnd"] is JsonValue ohv && ohv.TryGetValue<long>(out var oh))
            {
                lastOpenedHwnd = oh;
                lastWinSpec = JsonValue.Create(oh);
            }
            else if (tool == "launch" && stepRes["window"]?["hwnd"] is JsonValue lhv && lhv.TryGetValue<long>(out var lh))
            {
                lastOpenedHwnd = lh;
                lastWinSpec = JsonValue.Create(lh);
            }
            else if (stepRes["window"]?["hwnd"] is JsonValue whv && whv.TryGetValue<long>(out var wh))
            {
                lastWinSpec = JsonValue.Create(wh);
            }
            else if (stepArgs["window"] != null)
            {
                lastWinSpec = stepArgs["window"].DeepClone();
            }

            bool verifyFailed = tool == "verify" && stepRes["ok"] is JsonValue ov && ov.TryGetValue<bool>(out var ob) && !ob;
            var entry = new JsonObject
            {
                ["step"] = i, ["tool"] = tool, ["ok"] = !verifyFailed, ["ms"] = stepT.ElapsedMilliseconds, ["result"] = stepRes,
            };
            if (verifyFailed)
            {
                entry["verify_failed"] = true;
                results.Add(entry);
                if (failedStep < 0) { failedStep = i; failCode = "verify_failed"; failMsg = "step " + i + " (verify): conditions not met"; }
                if (stopOnError) break;
                continue;
            }
            results.Add(entry);
            completed++;
        }

        var res = new JsonObject
        {
            ["ok"] = failedStep < 0,
            ["completed"] = completed,
            ["total"] = parsed.Count,
            ["results"] = results,
            ["ms"] = t0.ElapsedMilliseconds,
        };
        if (failedStep >= 0) res["failed_step"] = failedStep;
        if (afterRead != null)
        {
            Win lastWin = null;
            var spec = lastWinSpec ?? defaultWin;
            if (spec != null) { try { lastWin = Wins.Resolve(spec); } catch (ToolError) { } }
            AttachAfterRead(res, lastWin, afterRead, compact, closed: lastClosed, openedHwndHint: lastOpenedHwnd);
        }
        if (failedStep >= 0 && stopOnError)
            throw new ToolError(failCode ?? "batch_failed", failMsg ?? "batch failed at step " + failedStep, res);
        return res;
        }
        finally { batchTargets = outerTargets; }
    }

    /// The act step at index 'from' has to search its target anyway: let the same bounded walk also look for the
    /// selectors of the later act steps on the same window (one walk instead of one per step). Only a single, complete
    /// match is kept; everything else (not there yet, ambiguous, cut off) is searched normally when its step runs.
    /// Never fails a batch: any error here just leaves the normal search to report it.
    static void ResolveAhead(List<(string tool, JsonObject args)> parsed, int from, JsonNode defaultWin)
    {
        try
        {
            var spec = parsed[from].args["window"];
            if (spec == null || parsed[from].args["target"] is not JsonObject) return;
            var w = Wins.Resolve(spec);
            if (TargetKey(w, parsed[from].args["target"]) is not string firstKey || batchTargets.ContainsKey(firstKey)) return;
            string specJson = spec.ToJsonString();
            var queries = new List<(string key, JsonObject sel, int need)>();
            for (int j = from; j < parsed.Count; j++)
            {
                var (tool, args) = parsed[j];
                if (tool != "act" || args["target"] is not JsonObject sel) continue;
                var ws = args["window"] ?? defaultWin;
                if (ws == null || ws.ToJsonString() != specJson) continue;
                if (TargetKey(w, sel) is not string k || batchTargets.ContainsKey(k) || queries.Any(q => q.key == k)) continue;
                queries.Add((k, sel, 2));
            }
            if (queries.Count < 2 || PendingCall(w.Pid)) return;
            Guard(w);
            var hits = MultiSearch(w, queries, new Deadline(4000), pass2Keys: new HashSet<string> { firstKey });
            foreach (var q in queries)
                if (hits.TryGetValue(q.key, out var h) && h.found.Count == 1 && h.trunc == null)
                    batchTargets[q.key] = h.found[0].e;
        }
        catch (ToolError) { }
        catch (COMException) { }
    }
}

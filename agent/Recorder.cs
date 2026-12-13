using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kraft;

/// Action recorder (tool "record"): while a recording runs, every changing kraft call (act, menu, close, launch, kill)
/// becomes a step with an image of the window before and after, the target element framed in the before image, a
/// human caption, effect, timing and errors. Passed-through cua-driver calls that change something are listed as
/// text-only steps. After every step the report is rewritten (index.html, steps.md, steps.json), so an interrupted
/// recording still leaves a readable report.
///
/// Privacy: images go through Capture.Run (allowlist, capture filters from extensions); windows of processes outside the
/// allowlist are never captured. Secret input (secret:true, password fields) is never shown as text, and the field is
/// blacked out in this and every later image while its window exists (images overlapping that window are dropped if
/// the field position is unknown). The folder <root>\recordings is readable
/// only by the agent's account, SYSTEM and Administrators (not by other users like the program folder).
/// The state survives an agent restart (idle exit): recordings\active.json.
static class Recorder
{
    static readonly object gate = new();
    static Session cur;
    static bool resumed;
    const int MaxDim = 1600, Quality = 82;

    class Session
    {
        public string Id, Dir, Label = "", Lang = "en", Images = "both", Started, Ended;
        public bool ShowText = true;
        public int MaxSteps = 300, Steps;
        public List<JsonObject> Entries = new();
        public List<SecretField> Secrets = new();
    }

    /// A field that received secret input: blacked out in every later image while its window exists, because the
    /// field keeps showing the text (only password fields mask it). Rel: field rectangle relative to the window
    /// [dx, dy, w, h]; null when the position is unknown, then no image that overlaps the window is kept.
    sealed class SecretField
    {
        public long Hwnd;
        public double[] Rel;
    }

    static readonly JsonSerializerOptions JsonOpt = new()
    {
        WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    static string Root => Path.Combine(Config.Dir, "recordings");
    static string ActiveFile => Path.Combine(Root, "active.json");

    public static bool Active { get { Resume(); lock (gate) return cur != null; } }

    /// Extra time budget for a recorded call (two captures, PrintWindow may need several tries).
    public static int ExtraBudget(string tool) => RecordText.Records(tool) && Active ? 10000 : 0;

    // ------------------------------------------------------------ Tool

    public static JsonObject Tool(JsonObject a)
    {
        Resume();
        var action = a.Str("action") ?? "status";
        switch (action)
        {
            case "start": return Start(a);
            case "stop": return Stop();
            case "status":
                lock (gate)
                    return cur == null ? new JsonObject { ["recording"] = false, ["enabled"] = Config.Recording }
                        : new JsonObject { ["recording"] = true, ["session"] = cur.Id, ["label"] = cur.Label, ["steps"] = cur.Steps,
                                           ["started"] = cur.Started, ["dir"] = cur.Dir, ["report"] = Path.Combine(cur.Dir, "index.html") };
            case "list": return List();
            default: throw new ToolError("bad_args", "action: start | stop | status | list");
        }
    }

    static JsonObject Start(JsonObject a)
    {
        if (!Config.Recording) throw new ToolError("not_allowed", "Recording is disabled in config.json (recording)");
        lock (gate)
        {
            if (cur != null)
                throw new ToolError("already_recording", "A recording is already running; stop it first (record {action:\"stop\"})",
                    new JsonObject { ["session"] = cur.Id, ["steps"] = cur.Steps });
            var images = (a.Str("images") ?? "both").ToLowerInvariant();
            if (images is not ("both" or "after" or "none")) throw new ToolError("bad_args", "images: both | after | none");
            var label = (a.Str("label") ?? "").Trim();
            if (label.Length > 120) label = label[..120];
            var slug = RecordText.Slug(label);
            var id = DateTime.Now.ToString("yyyyMMdd-HHmmss") + (slug != "" ? "-" + slug : "");
            EnsureRoot();
            var dir = Path.Combine(Root, id);
            if (Directory.Exists(dir)) throw new ToolError("busy", "A recording with this name was started this second; try again");
            Directory.CreateDirectory(dir);
            cur = new Session
            {
                Id = id, Dir = dir, Label = label, Lang = RecordText.NormLang(a.Str("lang")), Images = images,
                ShowText = a.Bool("show_text", true), MaxSteps = Math.Clamp(a.Int("max_steps", 300), 1, 1000),
                Started = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            SaveActive();
            WriteReport(cur);
            Log.Write("record start " + id);
            return new JsonObject
            {
                ["recording"] = true, ["session"] = id, ["dir"] = dir, ["report"] = Path.Combine(dir, "index.html"),
                ["hint"] = "Every act, menu, close, launch and kill is now recorded with images before and after; stop with record {action:\"stop\"}",
            };
        }
    }

    static JsonObject Stop()
    {
        lock (gate)
        {
            if (cur == null) throw new ToolError("not_recording", "No recording is running");
            var s = cur;
            s.Ended = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            WriteReport(s);
            try { File.Delete(ActiveFile); } catch (Exception e) { Log.Write("record: active.json not deleted: " + e.Message); }
            cur = null;
            Log.Write("record stop " + s.Id + " steps=" + s.Steps);
            int errors = s.Entries.Count(e => (bool?)e["ok"] != true);
            return new JsonObject
            {
                ["recording"] = false, ["session"] = s.Id, ["steps"] = s.Entries.Count, ["errors"] = errors, ["dir"] = s.Dir,
                ["report"] = Path.Combine(s.Dir, "index.html"), ["markdown"] = Path.Combine(s.Dir, "steps.md"),
                ["images"] = s.Entries.Sum(e => (e["images"]?["before"] != null ? 1 : 0) + (e["images"]?["after"] != null ? 1 : 0)),
                ["truncated"] = s.Steps > s.MaxSteps ? true : null,
            };
        }
    }

    static JsonObject List()
    {
        var arr = new JsonArray();
        if (Directory.Exists(Root))
            foreach (var d in Directory.GetDirectories(Root).OrderByDescending(x => x, StringComparer.Ordinal).Take(20))
            {
                int steps = 0;
                try { if (JsonNode.Parse(File.ReadAllText(Path.Combine(d, "steps.json")))?["steps"] is JsonArray sa) steps = sa.Count; } catch { }
                arr.Add(new JsonObject { ["session"] = Path.GetFileName(d), ["steps"] = steps, ["dir"] = d });
            }
        lock (gate) return new JsonObject { ["sessions"] = arr, ["recording"] = cur?.Id };
    }

    // ------------------------------------------------------------ Steps

    /// Runs a kraft tool call; while recording, records it as a step. Runs on the call's worker thread.
    public static JsonObject Wrap(string name, JsonObject args, Func<JsonObject> run)
    {
        Session s;
        int n;
        bool record;
        lock (gate)
        {
            if (!resumed) ResumeLocked();
            s = cur;
            record = s != null && RecordText.Records(name);
            n = record ? ++s.Steps : 0;
            if (record && n > s.MaxSteps)
            {
                if (n == s.MaxSteps + 1) Log.Write("record " + s.Id + ": max_steps " + s.MaxSteps + " reached, further steps are not recorded");
                record = false;
            }
            if (s != null && n > 0) SaveActive();
        }
        if (!record) return run();
        var notes = new List<string>();
        Win w = null;
        if (args["window"] != null) { try { w = Wins.Resolve(args["window"]); } catch (ToolError) { } }
        IntPtr owner = w?.Owner ?? IntPtr.Zero;
        Bitmap before = null;
        Native.RECT beforeRc = default;
        bool check = RecordText.Checks.Contains(name);
        if (s.Images == "both" && w != null && !check) before = Grab(w.H, out beforeRc, notes, s.Lang, "before");
        // scrub right away: the action may close the window, and with it the record of where its secret field is
        if (before != null && !ScrubSecrets(before, beforeRc, s))
        {
            before.Dispose(); before = null;
            notes.Add(s.Lang == "de" ? "Vorher-Bild weggelassen: enthält eine geheime Eingabe an unbekannter Stelle"
                                     : "before image omitted: contains secret input at an unknown position");
        }
        Uia.LastTargetRect = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        JsonObject res = null;
        Exception err = null;
        try { res = run(); }
        catch (Exception e) { err = e; }
        sw.Stop();
        var target = Uia.LastTargetRect;
        // remember secret input at once, before any further capture (also by a parallel call on the same window).
        // A failed call without secret:true counts only if the field was found (something may have been typed).
        bool typed = args["action"] is JsonValue av && av.TryGetValue<string>(out var act) && act is "set_value" or "type";
        bool flagged = args["secret"] is JsonValue fv && fv.TryGetValue<bool>(out var fb) && fb;
        bool secret = typed && !RecordText.TextShown(args, res, true);
        if (secret && (res != null || flagged || target != null)) RememberSecret(s, w, target, notes);
        Bitmap after = null;
        try
        {
            Native.RECT afterRc = default;
            IntPtr afterH = IntPtr.Zero;
            if (s.Images != "none")
            {
                afterH = AfterWindow(res, w, owner);
                if (afterH != IntPtr.Zero)
                {
                    Thread.Sleep(150);   // let the window finish painting after the verified effect
                    after = Grab(afterH, out afterRc, notes, s.Lang, "after");
                }
            }
            if (after != null && !ScrubSecrets(after, afterRc, s))
            {
                after.Dispose(); after = null;
                notes.Add(s.Lang == "de" ? "Nachher-Bild weggelassen: enthält eine geheime Eingabe an unbekannter Stelle"
                                         : "after image omitted: contains secret input at an unknown position");
            }
            if (target != null && !check)
            {
                if (before != null) Frame(before, beforeRc, target, n);
                else if (after != null && !secret) Frame(after, afterRc, target, n);
            }
            string prefix = "step-" + n.ToString("D4");
            string bf = Save(before, s.Dir, prefix + "-before.jpg", notes);
            string af = Save(after, s.Dir, prefix + "-after.jpg", notes);
            var entry = Entry(s, n, name, args, res, err, w, sw.ElapsedMilliseconds, bf, af, notes);
            lock (gate)
            {
                if (cur != s) return Finish(res, err);   // stopped meanwhile: the step belongs to no report
                s.Entries.Add(entry);
                WriteReport(s);
            }
        }
        catch (Exception e) { Log.Write("record step " + n + " failed: " + e.GetType().Name + ": " + e.Message); }
        finally { before?.Dispose(); after?.Dispose(); }
        return Finish(res, err);
    }

    static JsonObject Finish(JsonObject res, Exception err)
    {
        if (err != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(err).Throw();
        return res;
    }

    /// A passed-through cua-driver call (no images): listed so the report shows the whole sequence.
    public static void Pass(string name, JsonObject args, bool isError, long ms)
    {
        if (!RecordText.RecordPass(name)) return;
        lock (gate)
        {
            if (!resumed) ResumeLocked();
            var s = cur;
            if (s == null) return;
            int n = ++s.Steps;
            if (n > s.MaxSteps) { SaveActive(); return; }
            var notes = new List<string> { s.Lang == "de" ? "an cua-driver durchgereicht, ohne Bilder" : "passed through to cua-driver, no images" };
            var e = Entry(s, n, name, args ?? new JsonObject(), isError ? null : new JsonObject(), isError ? new ToolError("upstream_error", "") : null, null, ms, null, null, notes);
            e["passthrough"] = true;
            s.Entries.Add(e);
            SaveActive();
            try { WriteReport(s); } catch (Exception ex) { Log.Write("record report: " + ex.Message); }
        }
    }

    static JsonObject Entry(Session s, int n, string tool, JsonObject args, JsonObject res, Exception err, Win w, long ms,
                            string before, string after, List<string> notes)
    {
        var secrets = Log.SecretValues(args);
        JsonObject shownArgs;
        try { shownArgs = JsonNode.Parse(Log.Redact(args)) as JsonObject ?? new JsonObject(); } catch { shownArgs = new JsonObject(); }
        // only kraft's own act knows password fields; passed-through calls keep the redacted text
        if (tool == "act" && RecordText.TextShown(args, res, s.ShowText) && args["text"] is JsonValue tv && tv.TryGetValue<string>(out var txt))
            shownArgs["text"] = txt.Length > 500 ? txt[..500] + "…" : txt;
        var o = new JsonObject
        {
            ["step"] = n, ["time"] = DateTime.Now.ToString("HH:mm:ss"), ["timestamp"] = DateTime.Now.ToString("o"),
            ["tool"] = tool, ["caption"] = RecordText.Caption(tool, args, res, s.Lang, s.ShowText, w?.Title),
            ["ok"] = err == null, ["ms"] = ms, ["arguments"] = shownArgs,
        };
        if (res?["effect"] is JsonNode ef) o["effect"] = ef.DeepClone();
        if (RecordText.Checks.Contains(tool) && res != null)
        {
            o["effect"] = (bool?)res["ok"] == true ? "verified" : "verify_failed";
            if ((bool?)res["ok"] != true && res["checks"] is JsonArray ca)
                o["note"] = string.Join("; ", ca.OfType<JsonObject>().Where(c => (bool?)c["ok"] != true)
                    .Select(c => "#" + c["index"] + " " + ((string)c["reason"] ?? "not met")).Take(5));
        }
        if (res?["target"] is JsonObject t)
        {
            var to = new JsonObject();
            foreach (var k in new[] { "role", "name", "aid" }) if (t[k] != null) to[k] = t[k].DeepClone();
            o["target"] = to;
        }
        if (res?["opened"] is JsonArray op) o["opened"] = new JsonArray(op.Select(x => (JsonNode)(string)x?["title"]).ToArray());
        if (err is ToolError te) { o["code"] = te.Code; o["error"] = Log.Scrub(te.Message, secrets); }
        else if (err != null) { o["code"] = "error"; o["error"] = Log.Scrub(err.GetType().Name + ": " + err.Message, secrets); }
        if (w != null) o["window"] = new JsonObject { ["title"] = w.Title, ["process"] = w.Proc };
        o["images"] = new JsonObject { ["before"] = before, ["after"] = after };
        if (notes.Count > 0) o["note"] = o["note"] is JsonNode prev ? (string)prev + "; " + string.Join("; ", notes) : string.Join("; ", notes);
        return o;
    }

    /// Window for the after image: a newly opened window, else the same window, else its owner (dialog closed).
    static IntPtr AfterWindow(JsonObject res, Win w, IntPtr owner)
    {
        if (res?["opened"] is JsonArray op && op.Count > 0 && op[0]?["hwnd"] is JsonNode oh) return new IntPtr((long)oh);
        if (res?["window"]?["hwnd"] is JsonNode rh && w == null) return new IntPtr((long)rh);   // launch
        if (w != null && Native.IsWindow(w.H) && Native.IsWindowVisible(w.H)) return w.H;
        if (owner != IntPtr.Zero && Native.IsWindow(owner)) return owner;
        return IntPtr.Zero;
    }

    // ------------------------------------------------------------ Images

    static Bitmap Grab(IntPtr h, out Native.RECT rc, List<string> notes, string lang, string which)
    {
        rc = default;
        try
        {
            var r = Capture.Run(new JsonObject { ["window"] = (long)h, ["format"] = "png" });
            var data = Convert.FromBase64String((string)r["_image"]["data"]);
            var rr = r["rect"].AsArray();
            rc = new Native.RECT { Left = (int)rr[0], Top = (int)rr[1], Right = (int)rr[0] + (int)rr[2], Bottom = (int)rr[1] + (int)rr[3] };
            using var ms = new MemoryStream(data);
            using var img = Image.FromStream(ms);
            return new Bitmap(img);
        }
        catch (ToolError e)
        {
            notes.Add((lang == "de" ? (which == "before" ? "kein Vorher-Bild: " : "kein Nachher-Bild: ") : "no " + which + " image: ") + e.Code);
            return null;
        }
        catch (Exception e)
        {
            Log.Write("record capture: " + e.GetType().Name + ": " + e.Message);
            notes.Add(lang == "de" ? "Bild fehlgeschlagen" : "capture failed");
            return null;
        }
    }

    /// Target rectangle (screen pixels, UIA [x, y, w, h]) in image coordinates, clipped to the image.
    static Rectangle? ToImage(Bitmap b, Native.RECT rc, double[] t, int inflate)
    {
        if (t == null || t.Length != 4 || t[2] <= 0 || t[3] <= 0) return null;
        var r = Rectangle.FromLTRB((int)Math.Floor(t[0]) - rc.Left - inflate, (int)Math.Floor(t[1]) - rc.Top - inflate,
                                   (int)Math.Ceiling(t[0] + t[2]) - rc.Left + inflate, (int)Math.Ceiling(t[1] + t[3]) - rc.Top + inflate);
        r.Intersect(new Rectangle(0, 0, b.Width, b.Height));
        return r.Width > 0 && r.Height > 0 ? r : null;
    }

    /// Remembers where secret input went (window-relative), so later images of that window black it out as well.
    static void RememberSecret(Session s, Win w, double[] target, List<string> notes)
    {
        if (w == null) return;
        double[] rel = null;
        if (target is { Length: 4 } && Native.GetWindowRect(w.H, out var wr))
            rel = new[] { target[0] - wr.Left, target[1] - wr.Top, target[2], target[3] };
        lock (gate)
        {
            if (cur != s) return;
            s.Secrets.RemoveAll(f => f.Hwnd == (long)w.H && f.Rel != null && rel != null && f.Rel.SequenceEqual(rel));
            s.Secrets.Add(new SecretField { Hwnd = (long)w.H, Rel = rel });
            SaveActive();
        }
    }

    /// Blacks out every remembered secret field that lies in the image (screen coordinates). False: the image overlaps
    /// a window with secret input at an unknown position and must not be kept. Fields of closed windows are forgotten.
    static bool ScrubSecrets(Bitmap b, Native.RECT rc, Session s)
    {
        lock (gate)
        {
            int before = s.Secrets.Count;
            s.Secrets.RemoveAll(f => !Native.IsWindow((IntPtr)f.Hwnd));
            if (s.Secrets.Count != before && cur == s) SaveActive();
            foreach (var f in s.Secrets)
            {
                if (!Native.GetWindowRect((IntPtr)f.Hwnd, out var wr)) return false;
                if (f.Rel == null)
                {
                    if (wr.Left < rc.Right && rc.Left < wr.Right && wr.Top < rc.Bottom && rc.Top < wr.Bottom) return false;
                    continue;
                }
                Redact(b, rc, new[] { wr.Left + f.Rel[0], wr.Top + f.Rel[1], f.Rel[2], f.Rel[3] });
            }
            return true;
        }
    }

    static bool Redact(Bitmap b, Native.RECT rc, double[] t)
    {
        if (ToImage(b, rc, t, 2) is not Rectangle r) return false;
        using var g = Graphics.FromImage(b);
        g.FillRectangle(Brushes.Black, r);
        return true;
    }

    static readonly Color Accent = Color.FromArgb(255, 59, 48);

    /// Frames the target element: translucent fill, rounded outline and the step number in a badge.
    static void Frame(Bitmap b, Native.RECT rc, double[] t, int n)
    {
        if (ToImage(b, rc, t, 4) is not Rectangle r) return;
        using var g = Graphics.FromImage(b);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        float stroke = Math.Max(3f, Math.Min(b.Width, b.Height) / 300f);
        using (var fill = new SolidBrush(Color.FromArgb(40, Accent))) g.FillPath(fill, Rounded(r, 6));
        using (var pen = new Pen(Accent, stroke)) g.DrawPath(pen, Rounded(r, 6));
        var label = n.ToString();
        using var font = new Font("Segoe UI", Math.Max(11f, stroke * 4.2f), FontStyle.Bold, GraphicsUnit.Pixel);
        var sz = g.MeasureString(label, font);
        float d = Math.Max(sz.Width, sz.Height) + 6;
        float bx = r.Left - d / 2, by = r.Top - d / 2;
        bx = Math.Clamp(bx, 0, Math.Max(0, b.Width - d));
        by = Math.Clamp(by, 0, Math.Max(0, b.Height - d));
        using (var bg = new SolidBrush(Accent)) g.FillEllipse(bg, bx, by, d, d);
        using (var ring = new Pen(Color.White, 2f)) g.DrawEllipse(ring, bx, by, d, d);
        g.DrawString(label, font, Brushes.White, bx + (d - sz.Width) / 2, by + (d - sz.Height) / 2);
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        int d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        if (d < 2) { p.AddRectangle(r); return p; }
        p.AddArc(r.Left, r.Top, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Top, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.Left, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static string Save(Bitmap b, string dir, string file, List<string> notes)
    {
        if (b == null) return null;
        try
        {
            Bitmap outImg = b;
            if (Math.Max(b.Width, b.Height) > MaxDim)
            {
                double sc = (double)MaxDim / Math.Max(b.Width, b.Height);
                outImg = new Bitmap(Math.Max(1, (int)Math.Round(b.Width * sc)), Math.Max(1, (int)Math.Round(b.Height * sc)));
                using var g = Graphics.FromImage(outImg);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(b, 0, 0, outImg.Width, outImg.Height);
            }
            var enc = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)Quality);
            outImg.Save(Path.Combine(dir, file), enc, ep);
            if (!ReferenceEquals(outImg, b)) outImg.Dispose();
            return file;
        }
        catch (Exception e)
        {
            Log.Write("record save " + file + ": " + e.Message);
            notes.Add("image not saved");
            return null;
        }
    }

    // ------------------------------------------------------------ Files

    static void WriteReport(Session s)
    {
        var steps = s.Entries.Select(RecordText.StepFrom).ToList();
        File.WriteAllText(Path.Combine(s.Dir, "index.html"),
            RecordText.Html(s.Label, s.Lang, s.Started, s.Ended, Environment.MachineName, steps), new System.Text.UTF8Encoding(false));
        File.WriteAllText(Path.Combine(s.Dir, "steps.md"), RecordText.Markdown(s.Label, s.Lang, s.Started, steps), new System.Text.UTF8Encoding(false));
        var doc = new JsonObject
        {
            ["session"] = s.Id, ["label"] = s.Label, ["lang"] = s.Lang, ["started"] = s.Started, ["ended"] = s.Ended,
            ["machine"] = Environment.MachineName, ["kraft"] = Server.Version,
            ["steps"] = new JsonArray(s.Entries.Select(e => (JsonNode)e.DeepClone()).ToArray()),
        };
        File.WriteAllText(Path.Combine(s.Dir, "steps.json"), doc.ToJsonString(JsonOpt), new System.Text.UTF8Encoding(false));
    }

    static void SaveActive()
    {
        if (cur == null) return;
        var o = new JsonObject
        {
            ["session"] = cur.Id, ["label"] = cur.Label, ["lang"] = cur.Lang, ["images"] = cur.Images, ["show_text"] = cur.ShowText,
            ["max_steps"] = cur.MaxSteps, ["steps"] = cur.Steps, ["started"] = cur.Started,
            // positions only, never values
            ["secret_fields"] = new JsonArray(cur.Secrets.Select(f => (JsonNode)new JsonObject
            {
                ["hwnd"] = f.Hwnd, ["rel"] = f.Rel == null ? null : new JsonArray(f.Rel.Select(x => (JsonNode)x).ToArray()),
            }).ToArray()),
        };
        try { File.WriteAllText(ActiveFile, o.ToJsonString(JsonOpt)); }
        catch (Exception e) { Log.Write("record: active.json not written: " + e.Message); }
    }

    static void Resume() { lock (gate) if (!resumed) ResumeLocked(); }

    /// After an agent restart (idle exit, crash) the running recording continues where it stopped.
    static void ResumeLocked()
    {
        resumed = true;
        try
        {
            if (!File.Exists(ActiveFile) || !Config.Recording) return;
            var o = JsonNode.Parse(File.ReadAllText(ActiveFile)) as JsonObject;
            var id = (string)o?["session"];
            if (id == null || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.Contains("..")) return;
            var dir = Path.Combine(Root, id);
            if (!Directory.Exists(dir)) return;
            var s = new Session
            {
                Id = id, Dir = dir, Label = (string)o["label"] ?? "", Lang = RecordText.NormLang((string)o["lang"]),
                Images = (string)o["images"] ?? "both", ShowText = (bool?)o["show_text"] ?? true,
                MaxSteps = (int?)o["max_steps"] ?? 300, Steps = (int?)o["steps"] ?? 0, Started = (string)o["started"] ?? "",
            };
            try
            {
                if (JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "steps.json")))?["steps"] is JsonArray sa)
                    foreach (var e in sa) if (e is JsonObject eo) s.Entries.Add((JsonObject)eo.DeepClone());
            }
            catch { }
            s.Steps = Math.Max(s.Steps, s.Entries.Count == 0 ? 0 : (int?)s.Entries[^1]["step"] ?? 0);
            if (o["secret_fields"] is JsonArray sf)
                foreach (var f in sf.OfType<JsonObject>())
                {
                    var rel = f["rel"] is JsonArray ra && ra.Count == 4 ? ra.Select(x => (double)x).ToArray() : null;
                    if (f["hwnd"] != null) s.Secrets.Add(new SecretField { Hwnd = (long)f["hwnd"], Rel = rel });
                }
            cur = s;
            Log.Write("record resumed " + id + " steps=" + s.Steps);
        }
        catch (Exception e) { Log.Write("record resume failed: " + e.Message); }
    }

    /// recordings\ : full control for the agent's account, SYSTEM and Administrators only, no inherited entries
    /// (the program folder grants Users read access; screen images must not inherit that).
    static void EnsureRoot()
    {
        var di = new DirectoryInfo(Root);
        var sec = new DirectorySecurity();
        sec.SetAccessRuleProtection(true, false);
        var inh = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
        foreach (var sid in new[] { WindowsIdentity.GetCurrent().User, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            sec.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
        if (!di.Exists) di.Create(sec);
        else di.SetAccessControl(sec);
    }
}

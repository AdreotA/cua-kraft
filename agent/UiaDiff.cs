using System.Text.Json.Nodes;
using Interop.UIAutomationClient;

namespace Kraft;

// Snapshots of read results for "read since" (part of the static partial class Uia, see Uia.cs).
// A snapshot is the list of nodes of one read: identity key, ID handed out, output block without the ID.
static partial class Uia
{
    class SnapShot
    {
        public string Id, Sig;
        public long Hwnd;
        public List<(string key, string id, string content)> Nodes;
    }

    const int SnapsPerWindow = 8, SnapsTotal = 200;
    static readonly List<SnapShot> snapshots = new();   // oldest first
    static int snapCounter;

    /// Everything that changes what a read returns for the same window; a snapshot only fits a read with the same value.
    static string SnapSig(JsonObject a) =>
        string.Join("|", a["within"]?.ToJsonString() ?? "", a.Int("offset", 0), a.Str("view") ?? "", a.Int("max_elements", 400),
                    a.Int("max_children", 40), a.Int("max_depth", 30), a.Bool("rects", false), a.Bool("compact", false));

    static SnapShot SnapStore(long hwnd, string sig, List<(string key, string id, string content)> nodes)
    {
        lock (snapshots)
        {
            var s = new SnapShot { Id = "s" + (++snapCounter), Sig = sig, Hwnd = hwnd, Nodes = nodes };
            snapshots.Add(s);
            while (snapshots.Count(x => x.Hwnd == hwnd) > SnapsPerWindow) snapshots.Remove(snapshots.First(x => x.Hwnd == hwnd));
            while (snapshots.Count > SnapsTotal) snapshots.RemoveAt(0);
            return s;
        }
    }

    /// The snapshot "since" names ("latest" = newest of this window with the same read parameters), or null with the reason.
    static SnapShot SnapFind(long hwnd, string sig, string since, out string why)
    {
        why = null;
        lock (snapshots)
        {
            if (since == "latest")
            {
                var l = snapshots.LastOrDefault(x => x.Hwnd == hwnd && x.Sig == sig);
                if (l == null) why = "no earlier snapshot of this window with the same parameters (within, offset, view, max_elements, max_children, max_depth, rects)";
                return l;
            }
            var s = snapshots.FirstOrDefault(x => x.Id == since);
            if (s == null) why = "snapshot " + since + " is unknown (never issued, expired or the agent was restarted)";
            else if (s.Hwnd != hwnd) why = "snapshot " + since + " belongs to another window";
            else if (s.Sig != sig) why = "snapshot " + since + " was taken with other parameters (within, offset, view, max_elements, max_children, max_depth, rects)";
            else return s;
            return null;
        }
    }

    /// An ID that stays valid now points at the new element.
    static void SetRef(string id, IUIAutomationElement e, long hwnd)
    {
        lock (refGate) refs[id] = (e, hwnd);
    }

    static void DropRef(string id)
    {
        lock (refGate) refs.Remove(id);
    }

    /// Invalidate every ID of the window except the given ones.
    static void KeepRefs(long hwnd, HashSet<string> keep)
    {
        lock (refGate)
            foreach (var k in refs.Where(kv => kv.Value.hwnd == hwnd && !keep.Contains(kv.Key)).Select(kv => kv.Key).ToList()) refs.Remove(k);
    }
}

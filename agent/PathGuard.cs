using System.Security.AccessControl;
using System.Security.Principal;

namespace Kraft;

/// Checks that a file allowed by path (allow_paths) and every folder up to its rule's stem cannot be changed by normal
/// users, and that the stem's ancestors cannot be deleted, renamed or re-permissioned by them. The agent runs elevated:
/// a program it shows or starts from a folder a normal user can write to would let that user run code elevated.
/// Decisions in Decide.GuardTargets / Decide.GuardVerdict (unit-tested); this file only reads the ACLs.
static class PathGuard
{
    static readonly Dictionary<string, (string Verdict, long Tick)> cache = new(StringComparer.OrdinalIgnoreCase);

    /// null = protected, else the reason (first offending file or folder). Cached for 30 s unless fresh (launch).
    public static string Check(string fullPath, string stem, bool fresh)
    {
        var key = fullPath + "|" + stem;
        long now = Environment.TickCount64;
        if (!fresh)
            lock (cache)
                if (cache.TryGetValue(key, out var c) && now - c.Tick < 30_000) return c.Verdict;
        string verdict = null;
        try
        {
            foreach (var (path, chain) in Decide.GuardTargets(fullPath, stem))
            {
                verdict = One(path, chain);
                if (verdict != null) { verdict = path + ": " + verdict; break; }
            }
        }
        catch (Exception e) { verdict = "cannot read the permissions: " + e.Message; }
        lock (cache)
        {
            if (cache.Count > 500) cache.Clear();
            cache[key] = (verdict, now);
        }
        return verdict;
    }

    /// Check of the stem alone (at load time): the stem and its ancestors.
    public static string CheckStem(string stem)
    {
        try
        {
            if (!Directory.Exists(stem)) return stem + ": folder does not exist";
            foreach (var (path, chain) in Decide.GuardTargets(stem + "\\x.exe", stem).Skip(1))
                if (One(path, chain) is string v) return path + ": " + v;
            return null;
        }
        catch (Exception e) { return "cannot read the permissions: " + e.Message; }
    }

    static string One(string path, bool chain)
    {
        FileSystemSecurity sec;
        FileAttributes attr;
        if (File.Exists(path)) { attr = File.GetAttributes(path); sec = new FileInfo(path).GetAccessControl(); }
        else if (Directory.Exists(path)) { attr = File.GetAttributes(path); sec = new DirectoryInfo(path).GetAccessControl(); }
        else return "does not exist";
        var owner = (sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier)?.Value;
        var aces = sec.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Where(r => r.AccessControlType == AccessControlType.Allow && (r.PropagationFlags & PropagationFlags.InheritOnly) == 0)
            .Select(r => (((SecurityIdentifier)r.IdentityReference).Value, (uint)r.FileSystemRights));
        return Decide.GuardVerdict(owner, aces, chain, (attr & FileAttributes.ReparsePoint) != 0);
    }
}

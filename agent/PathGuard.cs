using System.Runtime.InteropServices;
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
    /// Volume GUID per drive letter, taken when a rule's stem was checked: a different volume under the same letter later
    /// (a disk brought along, formatted elsewhere with the same well-known ACLs) does not count.
    static readonly Dictionary<string, string> volumes = new(StringComparer.OrdinalIgnoreCase);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint GetDriveTypeW(string root);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetVolumeInformationW(string root, IntPtr name, int nameSize, out uint serial, out uint maxComp, out uint flags, IntPtr fs, int fsSize);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern bool GetVolumeNameForVolumeMountPointW(string mount, System.Text.StringBuilder name, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern int GetLongPathNameW(string shortPath, System.Text.StringBuilder longPath, int size);

    /// Long form of a path (8.3 short names expanded); null if it cannot be resolved.
    public static string LongPath(string p)
    {
        var sb = new System.Text.StringBuilder(1024);
        int n = GetLongPathNameW(p, sb, sb.Capacity);
        return n > 0 && n < sb.Capacity ? sb.ToString() : null;
    }

    /// null = the drive is a fixed local disk with persistent ACLs; else the reason. volume = its GUID name.
    static string Drive(string anyPath, out string volume)
    {
        volume = null;
        var root = anyPath[..2] + "\\";
        if (GetDriveTypeW(root) != 3 /* DRIVE_FIXED */) return root + ": not a fixed local disk";
        if (!GetVolumeInformationW(root, IntPtr.Zero, 0, out _, out _, out var flags, IntPtr.Zero, 0) || (flags & 0x8 /* FILE_PERSISTENT_ACLS */) == 0)
            return root + ": file system without permissions";
        var sb = new System.Text.StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPointW(root, sb, sb.Capacity)) return root + ": volume not identifiable";
        volume = sb.ToString();
        return null;
    }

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
            verdict = Drive(fullPath, out var vol);
            if (verdict == null)
                lock (volumes)
                    if (!volumes.TryGetValue(fullPath[..2], out var known) || !string.Equals(known, vol, StringComparison.OrdinalIgnoreCase))
                        verdict = fullPath[..2] + " is another volume than when the rule was loaded";
            if (verdict == null)
            foreach (var (path, level) in Decide.GuardTargets(fullPath, stem))
            {
                verdict = One(path, level);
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
            if (Drive(stem, out var vol) is string d) return d;
            if (!Directory.Exists(stem)) return stem + ": folder does not exist";
            foreach (var (path, level) in Decide.GuardTargets(stem + "\\x.exe", stem).Skip(1))
                if (One(path, level) is string v) return path + ": " + v;
            lock (volumes) volumes[stem[..2]] = vol;
            return null;
        }
        catch (Exception e) { return "cannot read the permissions: " + e.Message; }
    }

    static string One(string path, Decide.GuardLevel level)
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
        return Decide.GuardVerdict(owner, aces, level, (attr & FileAttributes.ReparsePoint) != 0);
    }
}

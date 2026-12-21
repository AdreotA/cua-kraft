using Kraft;
using Xunit;

namespace Kraft.Tests;

/// allow_paths (14.12.2026): programs allowed by folder and file name pattern instead of one entry per file name.
public class PathRuleTests
{
    static Decide.PathRule R(string p, bool launch = false) => Decide.ParsePathRule(p, launch, out _);

    [Theory]
    [InlineData(@"C:\Tools\Setup*.exe")]
    [InlineData(@"C:\Tools\**\windowsdesktop-runtime-*.exe")]
    [InlineData(@"D:\Install\Uninstall?.exe")]
    [InlineData(@"C:/Tools/a.exe")]
    public void GueltigeRegeln(string p) => Assert.NotNull(R(p));

    [Theory]
    [InlineData(@"\\server\share\x.exe")]          // UNC
    [InlineData(@"Tools\x.exe")]                  // relative
    [InlineData(@"C:\x.exe")]                      // no stem folder
    [InlineData(@"C:\**\x.exe")]                   // ** directly under the root
    [InlineData(@"C:\Users\*\x.exe")]              // wildcard in the folder part
    [InlineData(@"C:\Tools\**\bin\x.exe")]         // ** not the last folder
    [InlineData(@"C:\Tools\..\Users\x.exe")]       // ..
    [InlineData(@"C:\Tools\x.dll")]                // not an exe
    [InlineData(@"C:\Tools\**.exe")]               // ** in the file name
    [InlineData(@"C:\Tools\a:b.exe")]              // stream
    public void UngueltigeRegeln(string p)
    {
        Assert.Null(Decide.ParsePathRule(p, false, out var err));
        Assert.NotNull(err);
    }

    [Fact]
    public void MatchOnlyInStemAndWithPattern()
    {
        var r = R(@"C:\Tools\Setup*.exe");
        Assert.Equal(@"C:\Tools", r.Stem);
        Assert.True(Decide.PathMatch(r, @"c:\tools\SETUP-18.exe"));
        Assert.False(Decide.PathMatch(r, @"C:\Tools\sub\Setup1.exe"));       // no ** : no subfolders
        Assert.False(Decide.PathMatch(r, @"C:\ToolsX\Setup1.exe"));
        Assert.False(Decide.PathMatch(r, @"C:\Tools\Other.exe"));
        Assert.False(Decide.PathMatch(r, @"C:\Tools\..\Setup1.exe"));
        Assert.False(Decide.PathMatch(r, null));
        Assert.False(Decide.PathMatch(r, @"C:\Tools\Setup.exe:evil.exe"));   // data stream
        Assert.False(Decide.PathMatch(r, @"C:\Tools\SETUP~1.EXE"));          // 8.3 short name
        var d = R(@"C:\Tools\**\vendor_setup*.exe");
        Assert.True(Decide.PathMatch(d, @"C:\Tools\vendor_setup(v1.2.3-win64-2026-01-01).exe"));
        Assert.True(Decide.PathMatch(d, @"C:\Tools\a\b\vendor_setup1.exe"));
        Assert.False(Decide.PathMatch(d, @"C:\Toolsfoo\vendor_setup1.exe"));
        Assert.False(Decide.PathMatch(d, @"\\x\Tools\vendor_setup1.exe"));
    }

    [Fact]
    public void CheckTargetsChainAndAncestors()
    {
        const Decide.GuardLevel C = Decide.GuardLevel.Chain, A = Decide.GuardLevel.Ancestor, R = Decide.GuardLevel.Root;
        var t = Decide.GuardTargets(@"C:\A\B\c\d\x.exe", @"C:\A\B");
        Assert.Equal(new[] { (@"C:\A\B\c\d\x.exe", C), (@"C:\A\B\c\d", C), (@"C:\A\B\c", C), (@"C:\A\B", C), (@"C:\A", A), (@"C:\", R) }, t);
        Assert.Equal(new[] { (@"C:\A\x.exe", C), (@"C:\A", C), (@"C:\", R) }, Decide.GuardTargets(@"C:\A\x.exe", @"C:\A"));
    }

    const string Users = "S-1-5-32-545", Admins = "S-1-5-32-544", System = "S-1-5-18", AuthUsers = "S-1-5-11";

    [Fact]
    public void AclUrteil()
    {
        // Program Files: users read and execute only
        Assert.Null(Decide.GuardVerdict(Admins, new[] { (Admins, 0x1F01FFu), (System, 0x1F01FFu), (Users, 0x1200A9u) }, Decide.GuardLevel.Chain, false));
        // D:\ default: Authenticated Users Modify (0x1301BF) -> not protected
        Assert.NotNull(Decide.GuardVerdict(Admins, new[] { (AuthUsers, 0x1301BFu) }, Decide.GuardLevel.Chain, false));
        // C:\ root style: users may create folders (append) - fine for an ancestor, not for the chain
        Assert.Null(Decide.GuardVerdict(Admins, new[] { (AuthUsers, 0x4u) }, Decide.GuardLevel.Ancestor, false));
        Assert.NotNull(Decide.GuardVerdict(Admins, new[] { (AuthUsers, 0x4u) }, Decide.GuardLevel.Chain, false));
        // ancestor that users may delete/rename
        Assert.NotNull(Decide.GuardVerdict(Admins, new[] { (Users, 0x10000u) }, Decide.GuardLevel.Ancestor, false));
        // owned by a normal account (implicit ACL change)
        Assert.NotNull(Decide.GuardVerdict("S-1-5-21-1-2-3-1001", new[] { (Admins, 0x1F01FFu) }, Decide.GuardLevel.Chain, false));
        // data drive root: users "Modify" on the root itself (includes delete) is fine, delete child or ACL change is not
        Assert.Null(Decide.GuardVerdict(Admins, new[] { (AuthUsers, 0x1301BFu) }, Decide.GuardLevel.Root, false));
        Assert.NotNull(Decide.GuardVerdict(Admins, new[] { ("S-1-1-0", 0x1F01FFu) }, Decide.GuardLevel.Root, false));
        // write attributes on the file (enough for a reparse point)
        Assert.NotNull(Decide.GuardVerdict(Admins, new[] { (Users, 0x100u) }, Decide.GuardLevel.Chain, false));
        // link
        Assert.NotNull(Decide.GuardVerdict(Admins, new (string, uint)[0], Decide.GuardLevel.Chain, true));
    }
}

using Kraft;
using Xunit;

namespace Kraft.Tests;

public class AllowlistTests : IDisposable
{
    readonly string dir;

    public AllowlistTests()
    {
        dir = Path.Combine(Path.GetTempPath(), "kraft-allow-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        Config.Dir = dir;
        Config.StemCheck = null;
        Config.FileCheck = null;
        Config.ImagePath = null;
        Config.Ancestors = null;
        Config.IsLaunchedPid = null;
    }

    public void Dispose()
    {
        Config.Ancestors = null;
        Config.IsLaunchedPid = null;
        Config.ImagePath = null;
        try { Directory.Delete(dir, true); } catch { }
    }

    void Write(string rel, string json)
    {
        var full = Path.Combine(dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, json);
    }

    [Theory]
    [InlineData("*setup*.exe", "app_setup_1.2.exe", true)]
    [InlineData("*setup*.exe", "APP_SETUP.EXE", true)]
    [InlineData("unins???.exe", "unins000.exe", true)]
    [InlineData("unins???.exe", "unins00.exe", false)]
    [InlineData("is-*.tmp", "is-A1B2C.tmp", true)]
    [InlineData("notepad.exe", "notepad.exe", true)]
    [InlineData("notepad.exe", "notepad++.exe", false)]
    public void WildcardMatch_matches_case_insensitively(string pat, string text, bool want)
    {
        Assert.Equal(want, Decide.WildcardMatch(pat, text));
    }

    [Theory]
    [InlineData("notepad.exe", true)]
    [InlineData("*setup*.exe", true)]
    [InlineData("unins*.exe", true)]
    [InlineData("is-*.tmp", true)]
    [InlineData("*", false)]
    [InlineData("*.exe", false)]
    [InlineData("a*.exe", false)]
    [InlineData("C:\\Tools\\setup*.exe", false)]
    [InlineData("", false)]
    public void ValidAllowPattern_rejects_too_broad_wildcards(string pat, bool ok)
    {
        Assert.Equal(ok, Decide.ValidAllowPattern(pat, out _));
    }

    [Fact]
    public void Allow_wildcards_and_deny_precedence()
    {
        Write("config.json", """{"allow":["*setup*.exe","notepad.exe"],"deny":["bad_setup.exe","*pass*.exe"]}""");
        Config.Load();
        Assert.True(Config.Allowed("app_setup_2.exe"));
        Assert.True(Config.Allowed("notepad.exe"));
        Assert.False(Config.Allowed("bad_setup.exe"));
        Assert.True(Config.IsDenied("bad_setup.exe"));
        Assert.False(Config.Allowed("keepass.exe"));
        Assert.True(Config.IsDenied("keepass.exe"));
        Assert.False(Config.Allowed("other.exe"));
    }

    [Fact]
    public void AllowAll_blocklist_mode_allows_everything_except_deny()
    {
        Write("config.json", """{"allow_all":true,"deny":["keepass.exe"]}""");
        Write("config.d/10-extra.json", """{"deny":["mstsc.exe"]}""");
        Config.Load();
        Assert.True(Config.AllowAll);
        Assert.True(Config.Allowed("random_installer.exe"));
        Assert.False(Config.Allowed("keepass.exe"));
        Assert.False(Config.Allowed("mstsc.exe"));
        Assert.True(Config.IsDenied("mstsc.exe"));
    }

    [Fact]
    public void AllowAll_and_AllowChildren_are_forbidden_in_profiles()
    {
        Write("config.json", """{"allow":["notepad.exe"]}""");
        Write("config.d/10-bad.json", """{"allow_all":true}""");
        Assert.Throws<InvalidDataException>(() => Config.Load());

        File.Delete(Path.Combine(dir, "config.d", "10-bad.json"));
        Write("config.d/10-bad2.json", """{"allow_children":true}""");
        Assert.Throws<InvalidDataException>(() => Config.Load());
    }

    [Fact]
    public void AllowChildren_allows_descendants_of_allowed_or_launched_unless_denied()
    {
        Write("config.json", """{"allow":["setup.exe"],"deny":["blocked_child.exe"],"allow_children":true}""");
        Config.Load();
        Config.Ancestors = pid => pid switch
        {
            200 => new() { (100, "setup.exe") },
            300 => new() { (250, "helper.exe"), (100, "setup.exe") },
            400 => new() { (100, "setup.exe") },
            500 => new() { (99, "explorer.exe") },
            600 => new() { (550, "launcher.exe") },
            _ => new(),
        };
        Config.IsLaunchedPid = pid => pid == 550;

        Assert.True(Config.AllowedPid(200, "Au_.exe"));
        Assert.True(Config.AllowedPid(300, "msiexec.exe"));
        Assert.False(Config.AllowedPid(400, "blocked_child.exe"));   // deny wins even for child
        Assert.False(Config.AllowedPid(500, "unrelated.exe"));
        Assert.True(Config.AllowedPid(600, "child_of_launched.exe"));
    }

    [Fact]
    public void DecideWins_reports_denied_reason_distinct_from_not_in_allowlist()
    {
        var groups = DecideWins.GroupHidden(new[]
        {
            new DecideWins.HiddenWin("keepass.exe", true, 0x2000, Denied: true),
            new DecideWins.HiddenWin("other.exe", true, 0x2000, Denied: false),
            new DecideWins.HiddenWin("sys.exe", false, -1, Denied: true),
        }, 0x3000, 10);
        Assert.Equal(DecideWins.ReasonDenied, groups.Single(g => g.Proc == "keepass.exe").Reason);
        Assert.Equal(DecideWins.ReasonNotAllowed, groups.Single(g => g.Proc == "other.exe").Reason);
        Assert.Equal(DecideWins.ReasonForeign, groups.Single(g => g.Proc == "sys.exe").Reason);
    }
}

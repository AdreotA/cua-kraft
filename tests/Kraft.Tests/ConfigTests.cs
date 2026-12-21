using System.Text.Json.Nodes;
using Kraft;
using Xunit;

namespace Kraft.Tests;

/// Config is static: all cases in one class, xunit runs them sequentially.
public class ConfigTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "kraft-test-" + Guid.NewGuid().ToString("N"));

    public ConfigTests()
    {
        Directory.CreateDirectory(Path.Combine(dir, "config.d"));
        Config.Dir = dir;
    }

    public void Dispose() => Directory.Delete(dir, true);

    void Main(string json) => File.WriteAllText(Path.Combine(dir, "config.json"), json);
    void Profile(string name, string json) => File.WriteAllText(Path.Combine(dir, "config.d", name), json);

    [Fact]
    public void OhneConfigIstNichtsErlaubt()
    {
        Config.Load();
        Assert.Empty(Config.Allow);
        Assert.Empty(Config.Launch);
        Assert.Contains("kill_app", Config.PassDeny);
    }

    [Fact]
    public void ProfileErgaenzenAllowLaunchUndSperre()
    {
        Main("""{"allow":["mmc.exe"],"launch":{"a":["x.exe"]}}""");
        Profile("50-b.json", """{"allow":["notepad.exe"],"launch":{"b":["y.exe","--z"]},"passthrough_deny":["press_key"],"redact":[{"aid":"secret"}]}""");
        Profile("10-a.json", """{"redact":[{"aid":"pw"}]}""");
        Config.Load();
        Assert.True(Config.Allowed("MMC.EXE"));
        Assert.True(Config.Allowed("notepad.exe"));
        Assert.Equal(new[] { "y.exe", "--z" }, Config.Launch["b"]);
        Assert.Contains("press_key", Config.PassDeny);
        Assert.Contains("kill_app", Config.PassDeny);
        var files = Config.Sections("redact").Select(s => s.file).ToArray();
        Assert.Equal(new[] { "config.d/10-a.json", "config.d/50-b.json" }, files);
        Assert.Equal(new[] { "config.json", "config.d/10-a.json", "config.d/50-b.json" }, Config.Files.Select(f => f.file).ToArray());
    }

    [Fact]
    public void ProfilKannSperreNichtLockern()
    {
        Main("""{"allow":[]}""");
        Profile("50-x.json", """{"passthrough_deny":[]}""");
        Config.Load();
        Assert.Contains("clipboard_read", Config.PassDeny);
    }

    [Theory]
    [InlineData("instance", "\"other\"")]
    [InlineData("passthrough", "true")]
    [InlineData("desktop_capture", "true")]
    [InlineData("upstream_pipe", "\"x\"")]
    [InlineData("idle_minutes", "999")]
    public void KernschalterNurInConfigJson(string key, string value)
    {
        Main("""{"allow":[]}""");
        Profile("50-x.json", "{\"" + key + "\":" + value + "}");
        var e = Assert.Throws<InvalidDataException>(() => Config.Load());
        Assert.Contains(key, e.Message);
    }

    [Fact]
    public void ProfilOhneObjektIstFehler()
    {
        Main("""{}""");
        Profile("50-x.json", """[1,2]""");
        Assert.Throws<InvalidDataException>(() => Config.Load());
    }

    [Fact]
    public void UngueltigerInstanzname()
    {
        Main("""{"instance":"Bad Instance"}""");
        Assert.Throws<InvalidDataException>(() => Config.Load());
    }

    [Fact]
    public void InstallerExampleProfileLoads()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "examples", "config.d", "60-installer.json"))) d = d.Parent;
        Assert.NotNull(d);
        Main("{}");
        Profile("60-installer.json", File.ReadAllText(Path.Combine(d.FullName, "examples", "config.d", "60-installer.json")));
        Config.Load();
        Assert.True(Config.Allowed("msiexec.exe"));
        Assert.Empty(Config.Launch);
    }

    [Fact]
    public void UpstreamPathMustBeAFullExePathAndOnlyInConfigJson()
    {
        Main("{\"upstream_path\": \"C:\\\\Tools\\\\cua\\\\cua-driver.exe\", \"upstream_allow_unsigned\": true}");
        Config.Load();
        Assert.Equal(@"C:\Tools\cua\cua-driver.exe", Config.UpstreamPath);
        Assert.True(Config.UpstreamAllowUnsigned);
        Main("{\"upstream_path\": \"cua-driver.exe\"}");
        Assert.Throws<InvalidDataException>(() => Config.Load());
        Main("{}");
        Profile("p.json", "{\"upstream_allow_unsigned\": true}");
        Assert.Throws<InvalidDataException>(() => Config.Load());
        File.Delete(Path.Combine(dir, "config.d", "p.json"));
        Config.Load();
        Assert.Null(Config.UpstreamPath);
        Assert.False(Config.UpstreamAllowUnsigned);
        Assert.EndsWith("cua-driver.exe", Config.UpstreamPathOrDefault);
    }

    [Fact]
    public void AllowPathsNurMitGeschuetztemStammUndPruefung()
    {
        Main("""{"allow":["mmc.exe"]}""");
        Profile("60-pfad.json", """{"allow_paths":["C:\\Safe\\**\\Setup*.exe",{"path":"C:\\Safe\\Inst*.exe","launch":true},"C:\\Open\\x.exe","C:\\Data\\*\\x.exe"]}""");
        Config.StemCheck = stem => stem.StartsWith(@"C:\Open") ? stem + ": S-1-5-11 may write it" : null;
        Config.FileCheck = (file, stem, fresh) => file.Contains("Bad") ? "writable" : null;
        try
        {
            Config.Load();
            Assert.Equal(2, Config.AllowPaths.Count);
            Assert.Equal(2, Config.AllowPathsIgnored.Count);   // open stem, wildcard folder
            Assert.True(Config.Allowed("setup18.exe", @"C:\Safe\a\Setup18.exe"));
            Assert.False(Config.Allowed("setup18.exe", @"C:\Safe\a\Bad\Setup18.exe"));
            Assert.False(Config.Allowed("x.exe", @"C:\Open\x.exe"));
            Assert.True(Config.Allowed("mmc.exe", null));
            Assert.Null(Config.PathRuleFor(@"C:\Safe\a\Setup18.exe", true));         // rule without launch
            Assert.NotNull(Config.PathRuleFor(@"C:\Safe\Inst1.exe", true));
            Assert.Null(Config.PathRuleFor(@"C:\Safe\sub\Inst1.exe", true));          // no **
        }
        finally { Config.StemCheck = null; Config.FileCheck = null; }
    }

    [Fact]
    public void AllowPathsOhnePruefungVerweigert()
    {
        Main("""{"allow_paths":["C:\\Safe\\a.exe"]}""");
        Config.Load();
        Assert.False(Config.Allowed("a.exe", @"C:\Safe\a.exe"));   // no FileCheck (tests): refused
    }

    [Fact]
    public void GeaenderteProfileWerdenNeuGelesen()
    {
        Main("""{"instance":"kraft-t","allow":["mmc.exe"],"launch":{"a":["x.exe"]}}""");
        Config.Load();
        Assert.Null(Config.ReloadIfChanged());                 // unchanged
        Profile("50-neu.json", """{"allow":["neu.exe"],"launch":{"b":["y.exe"]}}""");
        Assert.Null(Config.ReloadIfChanged());
        Assert.True(Config.Allowed("neu.exe"));
        Assert.True(Config.Launch.ContainsKey("b"));
        Profile("50-neu.json", """{"allow":["neu.exe"],"launch":{"b":["z.exe"]}}""");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "config.d", "50-neu.json"), DateTime.UtcNow.AddSeconds(5));
        Config.ReloadIfChanged();
        Assert.Equal("z.exe", Config.Launch["b"][0]);
        Profile("60-kaputt.json", "{ nicht json");
        Assert.NotNull(Config.ReloadIfChanged());              // broken: reported, old state kept
        Assert.True(Config.Allowed("neu.exe"));
        Assert.Equal("z.exe", Config.Launch["b"][0]);
        Assert.NotNull(Config.ReloadIfChanged());              // reported on every call until fixed
        File.Delete(Path.Combine(dir, "config.d", "60-kaputt.json"));
        Assert.Null(Config.ReloadIfChanged());
        Main("""{"instance":"kraft-anders","allow":["mmc.exe"]}""");
        Config.ReloadIfChanged();
        Assert.Equal("kraft-t", Config.Instance);              // instance needs a restart
        Assert.False(Config.Launch.ContainsKey("a"));
    }

    [Fact]
    public void DoppelterLaunchNameIstNurEineWarnung()
    {
        Main("""{"launch":{"setup":["C:\\a\\setup.exe"]}}""");
        Profile("57-gleich.json", """{"allow":["neu.exe"],"launch":{"setup":["c:\\A\\setup.exe"]}}""");
        Config.Load();
        Assert.Empty(Config.LaunchIgnored);                     // same command: nothing to report
        Profile("58-anders.json", """{"launch":{"setup":["C:\\b\\setup.exe"],"mehr":["x.exe"]}}""");
        Config.Load();
        Assert.Single(Config.LaunchIgnored);
        Assert.Contains("58-anders.json", Config.LaunchIgnored[0].Rule);
        Assert.Equal(@"C:\a\setup.exe", Config.Launch["setup"][0]);   // the first definition stays
        Assert.True(Config.Launch.ContainsKey("mehr"));
        Assert.True(Config.Allowed("neu.exe"));
    }
    // kraft.exe mcp --allow: entries count like allow in config.json, with or without a file, and deny still wins
    [Fact]
    public void CommandLineAllowEntriesMergeIntoTheAllowList()
    {
        try
        {
            Config.ExtraAllow = new() { "notepad.exe", "*fixture*.exe" };
            Config.Load();
            Assert.True(Config.Allowed("notepad.exe"));
            Assert.True(Config.Allowed("kraft-fixture.exe"));
            Main("""{"allow":["mmc.exe"],"deny":["notepad.exe"]}""");
            Config.Load();
            Assert.True(Config.Allowed("mmc.exe"));
            Assert.False(Config.Allowed("notepad.exe"));
            Config.ExtraAllow = new() { "*.exe" };
            Assert.Throws<InvalidDataException>(() => Config.Load());
        }
        finally { Config.ExtraAllow = new(); }
    }
}

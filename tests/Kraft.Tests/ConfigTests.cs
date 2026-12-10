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
    public void DoppelterLaunchNameIstFehler()
    {
        Main("""{"launch":{"a":["x.exe"]}}""");
        Profile("50-x.json", """{"launch":{"A":["evil.exe"]}}""");
        Assert.Throws<InvalidDataException>(() => Config.Load());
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
}

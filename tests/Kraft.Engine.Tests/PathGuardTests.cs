using Kraft;
using Xunit;

namespace Kraft.Engine.Tests;

/// Permission checks of allow_paths rules (PathGuard.cs) on the real file system.
public class PathGuardTests
{
    [Fact]
    public void UserWritableFolderIsRefused()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kraft-guard-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "setup.exe"), "");
            Assert.NotNull(PathGuard.CheckStem(dir) ?? PathGuard.Check(Path.Combine(dir, "setup.exe"), dir, fresh: true));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void SystemFolderIsProtected()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.Null(PathGuard.CheckStem(sys));
        Assert.Null(PathGuard.Check(Path.Combine(sys, "notepad.exe"), sys, fresh: true));
    }

    [Fact]
    public void ShortNamesAreExpanded()
    {
        var sys = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.Equal(sys, PathGuard.LongPath(sys), ignoreCase: true);
    }
}

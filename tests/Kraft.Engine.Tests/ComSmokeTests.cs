using Interop.UIAutomationClient;
using Xunit;

namespace Kraft.Engine.Tests;

/// The hand-written UI Automation vtable bindings (UiaCom.cs) against the real COM server: slot numbers, BSTR and
/// VARIANT marshalling, reference counting and Dispose.
[Collection("desktop")]
public class ComSmokeTests
{
    readonly EngineSession s;
    public ComSmokeTests(EngineSession s) { this.s = s; }

    [Fact]
    public void ElementFromHandleReadsNameProcessAndClass()
    {
        var a = new CUIAutomation8();
        using var e = a.ElementFromHandle(s.App.Hwnd);
        Assert.NotNull(e);
        Assert.Equal("Kraft Fixture Engine", e.CurrentName);
        Assert.Equal(s.App.Process.Id, e.CurrentProcessId);
        Assert.Equal(50032 /* Window */, e.CurrentControlType);
        Assert.StartsWith("WindowsForms10.Window", e.CurrentClassName);
    }

    [Fact]
    public void RootElementAndWalkerReachTheFixture()
    {
        var a = new CUIAutomation8();
        using var root = a.GetRootElement();
        using var walker = a.ControlViewWalker;
        bool found = false;
        for (var c = walker.GetFirstChildElement(root); c != null && !found;)
        {
            found = c.CurrentProcessId == s.App.Process.Id;
            var next = walker.GetNextSiblingElement(c);
            c.Dispose();
            c = next;
        }
        Assert.True(found);
    }

    [Fact]
    public void ConditionsSearchAndComposeWithStringAndIntValues()
    {
        var a = new CUIAutomation8();
        using var window = a.ElementFromHandle(s.App.Hwnd);
        using var button = a.CreatePropertyCondition(30003 /* ControlType */, 50000 /* Button */);
        using var named = a.CreatePropertyCondition(30005 /* Name */, "Apply");
        using var both = a.CreateAndCondition(button, named);
        using var all = window.FindAll(TreeScope.TreeScope_Descendants, both);
        Assert.Equal(2, all.Length);
        using var first = all.GetElement(0);
        Assert.Equal("Apply", first.CurrentName);
        Assert.Contains(first.CurrentAutomationId, new[] { "applySource", "applyTarget" });
    }

    [Fact]
    public void DisposeIsIdempotentAndUseAfterDisposeThrowsInsteadOfCrashing()
    {
        var a = new CUIAutomation8();
        var e = a.ElementFromHandle(s.App.Hwnd);
        e.Dispose();
        e.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = e.CurrentName; });
        var c = a.CreateTrueCondition();
        c.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { a.CreateNotCondition(c); });
    }

    [Fact]
    public void ManyUndisposedWrappersAreReleasedByTheFinalizer()
    {
        var a = new CUIAutomation8();
        for (int i = 0; i < 2000; i++) _ = a.ElementFromHandle(s.App.Hwnd).CurrentName;
        GC.Collect();
        GC.WaitForPendingFinalizers();
        using var e = a.ElementFromHandle(s.App.Hwnd);
        Assert.Equal("Kraft Fixture Engine", e.CurrentName);
    }
}

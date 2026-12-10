using System.Diagnostics;

namespace Kraft;

/// Starter for the elevated agent (scheduled task <instance>-agent), replaces start-agent.vbs (VBScript is being
/// removed from Windows). Compiled ahead of time (NativeAOT): no .NET runtime is loaded, so the variables it strips
/// cannot act on the starter itself. Removes runtime variables a non-elevated process could use via HKCU\Environment
/// to load code into the agent's .NET runtime, then starts kraftw.exe serve without a window and waits for it.
static class Start
{
    static int Main()
    {
        var dir = AppContext.BaseDirectory;
        var psi = new ProcessStartInfo(Path.Combine(dir, "kraftw.exe"))
        {
            UseShellExecute = false,
            // working directory NOT bin: programs started by launch inherit it and would otherwise block updating bin
            WorkingDirectory = Environment.SystemDirectory,
        };
        psi.ArgumentList.Add("serve");
        foreach (var name in psi.Environment.Keys.Where(Decide.StripRuntimeVar).ToList()) psi.Environment.Remove(name);
        psi.Environment["DOTNET_EnableDiagnostics"] = "0";
        using var p = Process.Start(psi);
        if (p == null) return 1;
        p.WaitForExit();
        return p.ExitCode;
    }
}

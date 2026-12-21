namespace Kraft;

/// Platform-free decisions for window/process listing and capture hints (unit-tested in tests/Kraft.Tests).
static class DecideWins
{
    public const string ReasonNotAllowed = "not_in_allowlist";
    public const string ReasonDenied = "denied";
    public const string ReasonForeign = "other_account_or_higher_integrity";
    public const string NameExited = "?(exited)";

    public record HiddenWin(string Proc, bool Opened, int Integrity, bool Denied = false);
    public record HiddenGroup(string Proc, int Windows, string Reason);

    /// Integrity value for a process that could be opened but whose token could not be read: an unprivileged agent
    /// cannot read the token of an elevated process of its own user.
    public const int TokenUnreadable = -2;
    public const int HighIntegrity = 0x3000;

    /// A process kraft cannot open, or that runs at a higher integrity level than the agent, cannot be operated
    /// (UIPI blocks messages and UIA to it), whether or not it is allowed. An unreadable token counts as higher only
    /// for an agent below high integrity (the elevated agent reads every token of its own user).
    public static bool IsForeign(bool opened, int procIntegrity, int ownIntegrity) =>
        !opened || (procIntegrity >= 0 && ownIntegrity >= 0 && procIntegrity > ownIntegrity)
        || (procIntegrity == TokenUnreadable && ownIntegrity >= 0 && ownIntegrity < HighIntegrity);

    /// Text for a window kraft cannot operate because of UIPI, depending on how the agent runs.
    public static string ForeignMessage(string proc, bool agentElevated) => agentElevated
        ? "Process " + proc + " runs as another account or at a higher integrity level than the agent (e.g. SYSTEM): Windows " +
          "blocks input and UI Automation from the agent (UIPI), allowing it does not help. Answer the window at the console"
        : "Process " + proc + " runs elevated (as administrator) or as another account, and cua-kraft runs unprivileged: Windows " +
          "blocks input and UI Automation from a lower integrity level (UIPI), allowing it does not help";

    public static string ForeignHint(bool agentElevated) => agentElevated
        ? "answer the window at the console"
        : "start the program without \"Run as administrator\", or use the elevated server mode (docs/REMOTE.md), whose " +
          "configuration only administrators can change";

    public static string HiddenReason(bool opened, int procIntegrity, int ownIntegrity, bool denied = false) =>
        IsForeign(opened, procIntegrity, ownIntegrity) ? ReasonForeign : denied ? ReasonDenied : ReasonNotAllowed;

    /// Name from the process snapshot; null there = the process is gone.
    public static string FallbackName(string snapshotName) => string.IsNullOrEmpty(snapshotName) ? NameExited : snapshotName;

    /// Hidden windows per process (name and count, never titles). The foreign reason wins if any window of the process is foreign.
    public static List<HiddenGroup> GroupHidden(IEnumerable<HiddenWin> ws, int ownIntegrity, int max)
    {
        return ws.GroupBy(w => w.Proc, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new HiddenGroup(g.Key, g.Count(),
                g.Any(w => IsForeign(w.Opened, w.Integrity, ownIntegrity)) ? ReasonForeign
                : g.Any(w => w.Denied) ? ReasonDenied : ReasonNotAllowed))
            .Take(max).ToList();
    }

    /// WTS_CONNECTSTATE_CLASS
    public static string ConnectStateName(int s) => s switch
    {
        0 => "Active", 1 => "Connected", 2 => "ConnectQuery", 3 => "Shadow", 4 => "Disconnected", 5 => "Idle",
        6 => "Listen", 7 => "Reset", 8 => "Down", 9 => "Init", _ => s < 0 ? "Unknown" : "State" + s,
    };

    /// State -1 = could not be queried: no claim either way.
    public static bool ScreenMayBeStale(int state) => state > 0;

    public static string StaleHint(int state) =>
        "session " + ConnectStateName(state) + ": the desktop image may be old; use method printwindow on a window";

    /// Last DWM composition older than this: the screen image may be old although the session is Active (a VM console
    /// nobody looks at: the desktop clock in the image was 22 h old, 09.12.2026). The taskbar clock alone makes DWM
    /// compose at least once a minute on a live display.
    public const long ComposeStaleMs = 120_000;

    public static bool ComposeStale(long ageMs) => ageMs > ComposeStaleMs;
}

# Benchmark suite

A reproducible comparison of three Windows desktop automation MCP servers on the same machine, with the same tasks,
each driven the way its own documentation describes:

| Tool | Version | Started as |
|---|---|---|
| cua-kraft | this repository | `kraft.exe mcp --allow <programs> --config-dir <folder>` (local, unprivileged) |
| [agent-desktop](https://github.com/vercel-labs/agent-desktop) | 1.4.1 | `agent-desktop.exe mcp` |
| [Cua Driver](https://github.com/trycua/cua) (`cua-driver-rs`) | 0.82.1 | `cua-driver.exe mcp` |

Results and a discussion are in [docs/BENCHMARKS.md](../docs/BENCHMARKS.md). The raw result lines of the published
runs are in [results/](results/).

## What runs

| Task | Program | Done when |
|---|---|---|
| `fixture-duplicate-buttons` | fixture | the "Apply" button inside the "Target" group is pressed (two buttons share the name) |
| `fixture-unnamed-combo` | fixture | "Blue" is chosen in a drop-down list without a name or label |
| `fixture-modal-dialog` | fixture | "Settings..." opens a modal WinForms dialog; a text is typed and OK is pressed |
| `fixture-context-menu` | fixture | "Item 0042" is deleted through its context menu |
| `fixture-large-list` | fixture | "Item 1500" is selected in a list view with 2000 rows |
| `fixture-three-steps` | fixture | a text is typed, "Enabled" is ticked and "Save" is pressed |
| `fixture-menu-bar` | fixture | View > Sort > By size is chosen in the menu bar |
| `notepad-type` | Notepad | a line of text is in the document |
| `calculator-12x34` | Calculator | 12 × 34 = is entered; the display shows 408 |
| `eventvwr-system-log` | Event Viewer | the System log is read and contains the newest event |
| `certmgr-trusted-roots` | Certificates (current user) | the trusted root certificates are listed |
| `explorer-rename` | File Explorer | `alpha.txt` is renamed to `beta.txt` |

The fixture is a small WinForms app in [fixture/](fixture/) (`kraft-fixture.exe`, also used by the engine tests). It
writes every user-visible effect to a log file with a timestamp, so success is decided by the application itself and
not by the tool under test.

## Rules

- **Same start for everyone.** Each run starts a fresh application window; starting it is not timed. Each tool is
  pointed at that window the way its API expects: Cua Driver by process ID, cua-kraft by process ID or (Calculator,
  File Explorer) by title, agent-desktop by the window ID from `desktop_list_windows`, which costs about 0.02 s per call.
- **Time** is the wall time from the first tool call to the observed effect: for the fixture tasks, until the
  fixture's own log shows every expected event (at most 5 s after the last call); for the Windows tasks, until the last
  tool call returns.
- **Independent check.** Windows tasks are checked after the timed part with
  [verify.ps1](verify.ps1) (UI Automation from .NET Framework, `wevtutil`) or the file system. A run that the tool
  reports as done but that fails the check counts as a failure.
- **Headless.** No tool may bring a window to the foreground or move the physical mouse or keyboard; every tool runs
  with its defaults for that. agent-desktop's `right-click` refuses to run headless (`POLICY_DENIED`), which is why its
  context menu task fails by design and is reported as such.
- **Accessibility tree only.** No screenshots, OCR or vision models. All three tools can take screenshots; none of the
  tasks needs one.
- **One scripted sequence per tool and task**, written from the tool's documentation and its `tools/list`, with the
  fewest calls the tool offers (for example `menu` with a whole path in cua-kraft, `computer` with several actions in
  Cua Driver, `desktop_find` plus `desktop_click` in agent-desktop). The sequences are in [run.py](run.py), functions
  `f1_*` to `f7_*` and `w1_*` to `w5_*`. Suggestions for faster or more idiomatic sequences are welcome.
- **No retries** beyond what a tool asks for itself (Cua Driver's "observe again" answer is followed once).
- Result lines hold times, call counts and short error codes only, never tool output.

## Requirements

- Windows 10 or 11 (x64), English UI (the scripts name windows and controls by their English text).
- Internet access for `setup.ps1`; no administrator rights.
- Event Viewer and the Certificates snap-in run without elevation (`__COMPAT_LAYER=RunAsInvoker`).
- File Explorer with its default setting "Hide extensions for known file types" (the rename task looks for `alpha`).
- The fixture, built with the .NET 8 SDK:
  `dotnet build bench/fixture/KraftFixture.csproj -c Release`, or set `KRAFT_FIXTURE` to a built `kraft-fixture.exe`.

## Run it

```powershell
# 1. download the tools under test and a private Python (every download must match its pinned SHA-256)
powershell -ExecutionPolicy Bypass -File bench\setup.ps1 -Kraft <path to cua-kraft.zip>

# 2. optional: dump each server's tools/list to bench\out\tools-<name>.json
bench\tools\python\python.exe bench\discover.py

# 3. run every task 5 times with every tool (about 40 minutes)
bench\tools\python\python.exe bench\run.py --runs 5 --out bench\out\results.jsonl

# 4. summary table
bench\tools\python\python.exe bench\summarize.py bench\out\results.jsonl
```

`--tools` and `--tasks` take comma-separated subsets. `--debug <folder>` writes a transcript per run, including tool
output; keep those private, they may show window contents of your machine. Leave the machine alone during a run:
windows that open on top change the results of every tool.

Without `-Kraft`, put a release of cua-kraft into `bench\tools\cua-kraft\` or set `KRAFT_EXE`. `AGENT_DESKTOP_EXE` and
`CUA_DRIVER_EXE` point the runner at other builds of the competitors.

## Limits

- One machine, one screen size, one UI language. Numbers on another machine will differ; the ratios are what matters.
- Five runs per task: enough to see stable differences and failures, not small ones.
- The tasks are biased toward classic Win32, WinForms and MMC applications, which is what cua-kraft is built for.
  agent-desktop and Cua Driver also automate macOS, browsers and Electron apps, which this suite does not cover.
- agent-desktop limits each request to 10 s and a node budget for the accessibility tree; tasks that exceed them fail
  with its own error codes (`TIMEOUT`, `APP_UNRESPONSIVE`), which are reported unchanged.

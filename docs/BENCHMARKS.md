# Benchmarks

Screenshot-based computer use looks at pixels and clicks coordinates, and needs an image (and a vision model) for every
step. kraft reads the window's UI Automation tree, addresses controls by name or ID and acts in the background (no
mouse, no focus change), then reports what changed (`window_opened`, `changed`, `unchanged`, ...). We have not
benchmarked kraft against a vision-model agent; the comparisons below are against two other accessibility-tree MCP
servers.

## cua-kraft vs. agent-desktop vs. Cua Driver (2026-12-21)

Measured with the [benchmark suite in `bench/`](../bench/README.md), which anyone can rerun: 12 tasks, 5 runs per tool
and task, all three servers started as local stdio MCP servers on the same machine, headless, accessibility tree only
(no screenshots), and every result checked outside the tool (the fixture app's own event log, UI Automation from
PowerShell, `wevtutil`, or the file system). Raw result lines:
[`bench/results/2026-12-21-results.jsonl`](../bench/results/2026-12-21-results.jsonl).

| | |
|---|---|
| cua-kraft | 0.11.0 plus the unreleased changes of this version (local mode `kraft.exe mcp`) |
| agent-desktop | 1.4.1 (`agent-desktop.exe mcp`, release binary, checksum verified) |
| Cua Driver | `cua-driver-rs` 0.82.1 (`cua-driver.exe mcp`, release binary, checksum verified) |
| Machine | Windows 11 Enterprise Evaluation build 26300, English UI, Hyper-V VM with 4 vCPU (AMD Ryzen 7 5800X3D host) and 8 GB RAM, 1024×768 at 100 % |
| Command | `python bench\run.py --runs 5 --out bench\out\results.jsonl`, then `python bench\summarize.py bench\out\results.jsonl`; second Cua Driver run with `--tools cua-driver` |

Successful runs out of 5, median wall time from the first tool call to the observed effect (min to max in brackets),
and MCP calls per successful run. **Bold**: fastest tool that passed every run.

| Task | cua-kraft | agent-desktop | Cua Driver |
|---|---|---|---|
| Fixture: "Apply" in the second of two groups (duplicate names) | 5/5, **0.33 s** (0.33 to 0.34), 1 call | 5/5, 1.06 s (1.03 to 1.24), 3 calls | 5/5, 0.34 s (0.32 to 0.37), 3 calls |
| Fixture: drop-down list without name or label | 5/5, **0.16 s** (0.16 to 0.17), 1 call | 5/5, 1.05 s (1.04 to 1.07), 3 calls | 5/5, 0.36 s (0.33 to 0.38), 3 calls |
| Fixture: modal WinForms dialog, type, OK | 5/5, **1.20 s** (1.20 to 1.21), 3 calls | 0/5: `TIMEOUT` finding the dialog field | 0/5: "UIA provider did not answer" for the dialog |
| Fixture: context menu of a list row, Delete | 5/5, 1.87 s (1.82 to 1.90), 2 calls | 0/5: `POLICY_DENIED` (right click needs physical input) | 5/5, **0.54 s** (0.54 to 0.60), 4 calls |
| Fixture: select row 1500 of 2000 | 5/5, **0.28 s** (0.27 to 0.30), 1 call | 0/5: `APP_UNRESPONSIVE` (node budget) | 5/5, 1.71 s (1.65 to 1.72), 3 calls |
| Fixture: type, tick, Save | 5/5, 1.39 s (1.28 to 1.44), 1 call (`batch`) | 5/5, 1.86 s (1.85 to 1.89), 3 calls | 5/5, **0.48 s** (0.47 to 0.51), 3 calls |
| Fixture: menu bar View > Sort > By size | 5/5, **0.69 s** (0.68 to 0.71), 1 call | 5/5, 2.13 s (2.11 to 2.13), 9 calls | 0/5: menu items not in its view (also not when observing the whole window, see below) |
| Notepad: write a line | 5/5, **0.10 s** (0.10 to 0.11), 1 call | 5/5, 0.32 s (0.31 to 0.40), 3 calls | 5/5, 0.36 s (0.29 to 0.44), 3 calls |
| Calculator: 12 × 34 = | 5/5, 0.58 s (0.57 to 0.58), 1 call | 5/5, 2.94 s (2.94 to 2.95), 3 calls | 5/5, **0.51 s** (0.50 to 0.55), 3 calls |
| Event Viewer: read the System log | 5/5, **2.99 s** (2.94 to 3.08), 1 call | 5/5, 9.53 s (9.52 to 9.61), 2 calls | 5/5, 9.35 s (9.28 to 16.09), 2 to 3 calls; 0/5 in the second run below |
| Certificates: list the trusted root CAs | 5/5, **2.75 s** (2.71 to 2.94), 3 calls | 5/5, 20.36 s (20.18 to 20.66), 6 calls | 0/5: "UIA provider did not answer" for MMC |
| File Explorer: rename a file | 5/5, 1.85 s (1.70 to 2.60), 1 call | 5/5, 1.59 s (1.57 to 1.62), 4 calls | 5/5, **0.49 s** (0.48 to 0.51), 3 calls |
| **Passed** | **60 of 60** | 45 of 60 | 45 of 60 |

Size of the `tools/list` answer, which an MCP client sends to the model with every request: cua-kraft 20 720 bytes
(13 tools; this version lists them in 11 713 bytes), agent-desktop 43 826 bytes (75 tools), Cua Driver 7 251 bytes
(4 tools; tool counts from `bench/discover.py`, the runner records them from this version on). Starting the server
(`initialize`) took 0.01 to 0.03 s for all three.

**Second Cua Driver run.** After review, the runner was changed to record Cua Driver's own explanation when a view has
no usable rows, and the menu bar task now looks at the whole window once when the query does not show the menu. Cua
Driver was then run again with all 12 tasks, 5 runs each
([`bench/results/2026-12-21-cua-driver-rerun.jsonl`](../bench/results/2026-12-21-cua-driver-rerun.jsonl)). The
successful tasks took 0.05 to 0.2 s longer than in the main run. The modal dialog and the Certificates snap-in failed
again with "The UIA provider for class '…' did not answer", the menu bar failed again (the view of the whole window
lists the 50-row list but no menu bar), and this time Event Viewer failed 5 of 5 as well: its first observation of the
MMC window timed out after about 10 s and the retry after 7 s. In the main run the same observation returned after
about 9.3 s. Event Viewer is therefore a borderline case for Cua Driver on this machine. Cua Driver ran with its default walk limits (250 elements per
view and its default time limit); they can be raised in `~/.cua-driver/config.json` (`get_window_state.max_elements`,
`get_window_state.timeout_ms`), which might let it reach the menu bar and the slower MMC windows. We did not tune any
tool's settings. The failure texts quoted in
the main table come from the per-run transcripts (`--debug`), which are not published because they contain window
contents.

What the numbers say:

- **Cua Driver is faster on simple steps.** Its `computer` tool sends several actions in one call and returns without
  checking their effect ("Sent = outcome unconfirmed"). cua-kraft verifies every action before it answers: it waits
  until the program has been silent or the effect is visible. That costs time in the context menu (1.87 s vs. 0.54 s),
  the three-step form (1.39 s vs. 0.48 s, kraft's `batch` with default verification; `fast: true` was not used) and
  File Explorer (1.85 s vs. 0.49 s; the Name cell reads the new name back late, so kraft waits for it).
- **Where accessibility stalls, cua-kraft keeps going.** A WinForms button that opens a modal dialog blocks UI
  Automation to the whole program until the dialog closes; kraft clicks such buttons with a window message instead and
  reads the dialog natively, the other two time out. Cua Driver's UIA request to the MMC main window did not return
  within its 7 s limit in any run; kraft read the certificate list in 2.75 s.
- **Big Win32 lists** are read natively by kraft (0.28 s for row 1500 of 2000); agent-desktop stops at its node budget,
  Cua Driver needs 1.7 s.
- **agent-desktop** passes everything that can be done with semantic actions, but its right click is refused in
  headless mode by design, and it is the slowest in most tasks.

Limits: one machine, one UI language, five runs per task, and tasks chosen for classic Windows applications, which is
what cua-kraft is built for. agent-desktop and Cua Driver also cover macOS, browsers and Electron apps, which this
suite does not test. Each tool is driven by one scripted sequence written from its documentation; better sequences are
welcome as pull requests against [`bench/run.py`](../bench/run.py).

## Earlier measurements: cua-kraft 0.10.3 vs. Cua Driver 0.76.7 (2026-12-18)

On **2026-12-18** we compared **cua-kraft
0.10.3** against **Cua Driver 0.76.7** in a fresh Windows 11 Enterprise Evaluation VM (Hyper-V, 4 vCPU, 8 GB RAM,
1024×768 at 100 %, English UI). Both ran as local stdio MCP servers talking to their local named-pipe daemons
(`kraft.exe bridge` and `cua-driver.exe mcp`), with one script per tool and task, and every result checked outside the
tool. Neither tool wins everywhere.

### Microsoft Management Console snap-ins

Wall time per run including program start (unless noted), Cua Driver reading its accessibility tree with screenshots
off, and the Application log filled to 24 400 entries:

| Task | Cua Driver 0.76.7 (tree, no screenshots) | cua-kraft 0.10.3 |
|---|---|---|
| Certificates snap-in: open "Personal → Certificates", read the list | 5 of 5, median 14.66 s | 5 of 5, median **0.62 s** |
| Certificate export wizard to its last page, verify, then Cancel | 5 of 5, median 5.53 s (steps only) | 5 of 5, median **2.65 s** (single calls) / **0.99 s** (`batch` with `fast: true`, 1 MCP call) |
| Win32 context menu: All Tasks → Export... on a certificate | 0 of 3 (right-click sent, menu entries not addressable; `invoke_menu` failed) | 3 of 3, median **0.33 s** (`menu` with the whole path) |
| Event Viewer, System log: read the first 10 events | 5 of 5, median 9.04 s | 5 of 5, median **6.28 s** |
| Event Viewer, Application log (24 400 rows): first 10 events | 0 of 3 (Event Viewer crashed on every run) | 3 of 3, median **6.23 s** |
| Read the Application log 20 times in a row | 0 of 20 (3 crashes in 29.43 s) | **20 of 20**, 0 crashes (13.58 s) |

Notes:
- Cua Driver reads ran with `timeout_ms` 5000. In the certificates task, most of Cua Driver's 14.66 s is spent in three
  `get_window_state` calls of 3.8 to 5.1 s each.
- The export wizard was opened the same way for both (kraft's `menu` call) and only the wizard steps were timed, without
  pauses. In the `batch` variant, kraft executes all 7 wizard steps, `verify`, and `Cancel` in a single server-side MCP
  call with `fast: true`.
- In the Event Viewer tasks, kraft's `launch` waits for UI Automation readiness (`UiaReady`, ~1.35 s, added in 0.9.3 so
  the first `read`/`act` does not hit a timeout); individual `act` and `read` calls take 0.14–0.38 s, while `wait` waits
  ~4.2 s for Event Viewer to populate `ListViewItem-9`.

### Everyday Windows 11 apps

3 runs per tool and task; median time from the open window to the checked result (single calls, without `batch`).
Program start times are listed separately below:

| Task | Cua Driver 0.76.7 | cua-kraft 0.10.3 |
|---|---|---|
| Calculator: 12 × 34 =, read the display | 3 of 3, **2.53 s** | 3 of 3, 2.92 s |
| Notepad: type a line, File → Save as, file name, Save | 3 of 3, 3.64 s | 3 of 3, **1.10 s** |
| Settings: System → About, read the Windows edition | 3 of 3, 2.26 s | 3 of 3, **2.03 s** |
| File Explorer: rename a file (value of the Name cell) | 3 of 3, **0.18 s** | 3 of 3, 3.22 s |
| Edge, local web form: name, drop-down, checkbox, submit, read result | 3 of 3, 2.86 s | 2 of 3, **2.63 s** (see note) |
| Task Manager, Details: filter for Notepad, read its PID | 3 of 3, 5.01 s | 3 of 3, **2.07 s** |
| Program start (until the window is reported) | 0.63–1.34 s; Settings 4.2–4.5 s, Edge 4.9–5.1 s | **0.37–1.09 s** (Settings 0.55–1.02 s, Edge 0.37–0.41 s) |

Notes:
- **Verification cost:** kraft verifies the effect of every action (`changed`, `window_opened`, ...), whereas Cua Driver
  typically returns immediately without verifying. That explains most of the difference in Calculator (0.4 s) and File
  Explorer (where the Name cell does not read back the new name immediately, so kraft waits before reporting `changed`
  with a `value_check` note).
- **Edge first run:** kraft's run 0 in the web form task timed out waiting 20 s on Edge's very first cold launch in the
  fresh VM while its window title remained empty (`""`). Runs 1 and 2 succeeded in 2.56 s and 2.71 s (and Edge start
  took 0.37–0.41 s).
- **Background execution:** kraft ran all tasks in the background without stealing focus.

One VM, our own tasks, one script per tool; another agent may find faster paths in either tool (or combine kraft's
`batch` / `after_read` for fewer roundtrips). Any Cua Driver tool that kraft does not have is forwarded to Cua Driver if
it runs in the same session (see [`TOOLS.md`](TOOLS.md)), so with both installed an agent can use either. Older
benchmark runs (2026-12-03, kraft 0.6.7/0.6.8 vs. Cua Driver 0.73.0; 2026-10-28, kraft 0.1.0 vs. Cua Driver 0.34.0) are
preserved in git history.

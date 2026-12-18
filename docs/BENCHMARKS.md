# Benchmarks: cua-kraft vs. Cua Driver

Screenshot-based computer use looks at pixels and clicks coordinates, and needs an image (and a vision model) for every
step. kraft reads the window's UI Automation tree, addresses controls by name or ID and acts in the background (no
mouse, no focus change), then reports what changed (`window_opened`, `changed`, `unchanged`, ...). Screenshots stay
available (`screenshot`) and still win where no accessibility tree exists (games, canvas UIs).

We have not benchmarked kraft against a vision-model agent. What we measured on **2026-12-18** compares **cua-kraft
0.10.3** against **Cua Driver 0.76.7** in a fresh Windows 11 Enterprise Evaluation VM (Hyper-V, 4 vCPU, 8 GB RAM,
1024×768 at 100 %, English UI). Both ran as local stdio MCP servers talking to their local named-pipe daemons
(`kraft.exe bridge` and `cua-driver.exe mcp`), with one script per tool and task, and every result checked outside the
tool. Neither tool wins everywhere.

## Microsoft Management Console snap-ins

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

## Everyday Windows 11 apps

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

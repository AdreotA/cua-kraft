# Changelog

## Unreleased

### Added
- Visual fallback & unified input:
  - `read` with `visual: "auto"` (or `"always"`) detects windows with no readable client controls (canvas/owner-drawn windows, occluded web content, or UIA timeout with no Win32 controls) and attaches a window screenshot + `capture_id`, `rect`, `scale`, `visual_fallback: true` in the same call.
  - `screenshot` and visual `read` return a `capture_id` (`c1`, `c2`, ...) so coordinate actions map image pixels back to exact physical screen coordinates (accounting for `max_dim` downscaling, border trimming, region crops, and window movement) without implicit scaling bugs.
  - `act` adds visual pointer and keyboard actions (`double_click`, `right_click`, `drag`, `scroll`, `move`, `key`, coordinate `click`, and Unicode `type` without `target`), verified by pixel-diff (`visual_change`), window open/close, and WinEvents, while enforcing the allowlist, window bounds, `WindowFromPoint` occlusion checks, `respect_user_ms` idle guard, and optional `restore_focus`.
  - UIA-first fallback in one call: passing both `target` and `(x, y)` (with `capture_id`) to `act` tries UIA first and falls back to the visual point in the same call on `not_found` or `uia_timeout` (`method_fallback: "visual_point"`).
  - `after_read` supports `"visual"` (fresh window screenshot) and `"auto_visual"` (UIA diff/tree when readable, screenshot when not) on `act`, `menu`, `wait`, `launch`, and `batch`; `batch` also accepts `visual` and `restore_focus`.

### Fixed
- `menu`: a long command whose result was seen (`effect: "changed"`) no longer carries the hint "The menu owner is still
  busy" when the program answers again.

## 0.12.0 (2026-12-25)

Local mode without administrator rights, faster and shorter answers, and engine tests on a real desktop. Two breaking
changes, see "Changed"; selectors with unknown fields, which were ignored before, are refused now.

### Added
- Local unprivileged mode: `kraft.exe mcp [--allow a.exe,b.exe] [--config-dir <dir>]` is a stdio MCP server that runs as
  the calling user at its own integrity level, without administrator rights, OpenSSH server, scheduled task or key.
  Configuration and log default to `%LOCALAPPDATA%\cua-kraft`; `config.json` is optional. The elevated pipe, bridge and
  task mode is unchanged.
- Local mode: `launch` starts allowed programs of the Windows folder by file name (`notepad.exe`, `certmgr.msc` with
  `mmc.exe` allowed); a program whose manifest requires elevation is started as invoker (`run_as_invoker: true`).
- `foreign_integrity` errors carry `agent_elevated` and a `hint`; in the local mode the message names UIPI and the way
  out (start the program unelevated or use the elevated mode).
- Engine tests on a real Windows desktop (`tests/Kraft.Engine.Tests`, run in CI on `windows-latest`): the whole agent
  compiled against the neutral WinForms fixture `bench/fixture` (duplicate button names, unnamed combo box, check box,
  edit field, 2000-row list view with context menu, menu bar with submenu, modal dialog). Covers the COM vtable bindings,
  `read`, `find`, `act`, `menu`, `batch`, `wait`, `verify`, `windows`, and `kraft.exe mcp` started at medium integrity
  over stdio, including `foreign_integrity` for an elevated window. Every effect is checked in the fixture's own log.
- COM wrappers implement `IDisposable`; temporary arrays, conditions and probe elements on hot paths are released at
  once instead of waiting for the finalizer. A call through a disposed wrapper throws `ObjectDisposedException`.
- Benchmark suite `bench/`: the same 12 tasks (7 on the fixture, 5 on Notepad, Calculator, Event Viewer, the
  Certificates snap-in and File Explorer) with cua-kraft, agent-desktop and Cua Driver as local stdio MCP servers.
  `setup.ps1` downloads the tools and checks them against pinned SHA-256 values, `run.py` times every run until the effect is
  observed and checks it outside the tool, `summarize.py` prints the table. Results in `docs/BENCHMARKS.md`.
- Results and errors of kraft's own tools carry `screen_locked: true` while the agent's session is locked. Reading and
  operating windows works behind the lock screen, so callers had to look for the lock screen themselves.
- `window_not_found` lists `closest_windows`: open allowed windows with a similar title (a management console puts the
  selected node into its title, so an exact `title` stops matching after a click).
- `wait_timeout` lists `already_open` windows that matched a `window_opened` filter before the wait started, and says when
  the requested time was cut to the limit of 60 s.
- Fixture windows `mode=classic` (plain Win32 tree and list, a title that changes), `slowrows`, `slowcells` and
  `mode=slow` (late UI Automation answers) for the engine tests.

### Changed
- **Breaking:** `passthrough` and `desktop_capture` are off unless `config.json` turns them on. Configurations written
  before this release without these keys now get them off; add `"passthrough": true` or `"desktop_capture": true` to
  keep the previous behaviour.
- **Breaking:** the recorder writes English only; the `record` option `lang` is gone. `set_toggle` accepts `on`/`off`
  (and `true`/`false`) only.
- The hidden diagnostic tool `probe` is removed (it was not listed in `tools/list`).
- `tools/list` is 43 % smaller: 11.7 KB instead of 20.7 KB for the 13 core tools (about 28 KB before with the
  passthrough tools, which are now off by default). The descriptions are terse, defaults and limits are JSON Schema
  `default`/`maximum`, `act.action` is an `enum` (now including `nudge`), and empty `required` lists are left out.
  Every action, effect, error code and default is still listed; `docs/TOOLS.md` is the full reference. A unit test
  keeps the schema under 12 000 bytes.
- README: positioning as a headless Windows UI Automation MCP server, quick start with `kraft.exe mcp`, the two modes
  side by side, and a comparison with agent-desktop and Cua Driver from the benchmark suite.
- The installer keeps the previous version as `bin-old-<time stamp>` and still recognises and prunes backup folders of
  earlier versions. Package and staging names in the deploy scripts are English.
- Live tests address message box buttons and dialog fields by control ID instead of their German captions;
  `befunde_062.py` and `befunde_070.py` are now `findings_062.py` and `findings_070.py`.
- `menu` reports `effect: "changed"` as soon as the content of the window differs, instead of watching for a dialog for
  another 1.5 s: a context menu command takes 0.44 s instead of 1.77 s (neutral test window). A command without a
  visible change is still watched for 1.5 s. An explicit `verify_ms` watches that long for a window behind the first
  change, also for the menu bars of WPF and WinForms programs, where it ended with the first change before. Menu names
  in `steps`, errors and `available` are written without the `&` of the shortcut key.
- `set_value` and `type` look for a reaction of the program until it has been silent for 400 ms, not always 800 ms:
  0.53 s instead of 0.90 s per field.
- `read` prints a row of a Win32 list view once, natively and with the ID and state of its element (`Row 2 e18
  (selected): Alarm 003 | 10:15 | open`), instead of once as an element and once as native text or with one line per
  cell: 36 % fewer bytes for the test window. A diff (`since`) lists only the rows that changed, not the whole list
  again. `cells: true` still reads the cells as elements. Window objects in results leave out `owner` and flags that do
  not apply.
- The pre-push hook refuses every local branch that is not itself a `feat/<name>` branch (`ci/pre-push`).

### Fixed
- A number in a selector (`{"aid": 1157}`) was dropped without a word, so the selector matched every element. It now
  counts as its text; a criterion of another type is refused with `bad_args`.
- Whole numbers and truth values given as text (`"timeout_ms": "3000"`, `"window": "1234"`) are converted; anything else is
  `bad_args` naming the argument instead of `InvalidOperationException` or a JSON-RPC internal error. `"secret": "true"`
  masks like `"secret": true`.
- An unknown field in a selector (`{"role": "Button", "text": "Cancel"}`) was ignored, so `act` operated whatever
  matched the rest. It is `bad_args` now and the message names the field and the known ones; the same goes for window
  selectors. `{"id": "e12"}`, as results write an element, is accepted like `"e12"`.
- `menu` took the open menu itself for the effect of the command (WinForms and WPF menu bars) and ended with `changed`
  before a dialog that opens a second later; it now waits for the dialog (`window_opened`).
- `verify` ignored `class` and `pid` in `window_open` and `window_closed`; both count now, and so does `hwnd`: a window
  object copied from a result means that window, not every window with its title. The `title` of a `window_opened` filter
  is compared like everywhere else, without `&`, a trailing `...` and case.
- `act select` on a row of a Win32 list view selected nothing after 7.6 s if the window keeps the arrow keys for itself
  (WinForms does): kraft took the key for not processed yet. It now sees when the key has been handled, hands it to the
  list directly and has the row selected in 0.3 s.
- `read` with `max_children` above the number of rows lost cells of large Win32 list views to the time limit. The rows
  are read natively now, whatever limit is given: a list with 700 rows and 7 columns reads completely in 1.1 s instead
  of stopping after 4.1 s with half of the rows complete. Natively read rows have up to 32 columns instead of 8, and
  reading them ends with the time of the call (`truncated: "time"`, `[+N more, offset]`).
- `menu` with `context` took the system menu of the window for the context menu of the element: after a posted right
  click a tree or list passes the client point on as a screen point, which can lie on the title bar. The system menu is
  closed, the other ways are tried, and the error says so (`system_menu: true`).
- `screenshot` (`auto`) failed with `screen_unavailable` behind a lock screen when nothing covered the window, but worked
  when something did. It now always falls back to `PrintWindow`.
- `wait` with a `window_opened` filter missed a window that was already open and only got the matching title later
  (installer: "Installing" to "Completed"); it is reported with `title_changed: true`. The filter also takes `pid` and
  `hwnd`, which were ignored.
- `read` returned only the window, or `uia_timeout`, when a small dialog answered UI Automation too slowly. It now returns
  the Win32 view with the buttons (`uia_incomplete: true`).
- `read` with `native: true` lost every caption of a program Windows counts as hung; buttons and labels are listed now
  (`busy: true`).
- `wait` with `gone: true` and `verify` with `exists: false` were met for a missing window although the selector itself
  was invalid; `windows` ignored a filter of the wrong type. All three are `bad_args` now.
- Win32 list views of WinForms programs (`WindowsForms10.SysListView32.*`) get the native row handling of
  `SysListView32` (row search, read, signatures): a row of a 2000-row WinForms list is found in about 0.2 s instead of
  running into the search time limit.
- `act select` on a WinForms list view row replaces the selection: WinForms added the row to the selection, so the
  program saw several selected rows.
- The bridge (`kraft.exe bridge`) counted every response line containing the text `"id"` as an answer, so a notification
  quoting it could end the wait for a pending answer early; requests and responses are now recognised by their JSON
  structure.
- `menu` with `context` on a WinForms list view row opens the row's context menu with `WM_CONTEXTMENU` (keyboard
  position) instead of waiting for UIA first and then falling back to a right click: 1.9 s instead of 5.1 s.
- An unprivileged agent treated an elevated process of its own user as operable when it could open the process but not
  its token; such a process now counts as foreign (`TokenUnreadable`), so `read`/`act` fail at once instead of timing out.
- Passthrough accepts a cua-driver at the agent's own integrity level when the agent itself is not elevated.

## 0.11.0 (2026-12-21)

Event-driven effect verification and waiting, programs compiled ahead of time, faster window reads on Chromium/Electron and large native lists, and single-capture screenshots.

### Added
- Out-of-context WinEvent hooks (`SetWinEventHook`, own message-pump thread): a global hook for top-level window events (create, show, hide, destroy, foreground, dialog start/end, menu start/end) and refcounted per-process hooks for object events. `WaitEffect`, `wait`, `wait.any`, `verify` with `wait_ms` and `launch` sleep until an event arrives (or the poll interval ends) instead of sleeping blindly; without hooks the previous polling is unchanged.
- `act` ends an effect wait early with `effect: "unchanged"` and `quiet_exit: true` when the target program stays silent (no object event of its process, no top-level window event, last signature unchanged, window responsive): after 1000 ms in `verify: "full"` (the default; it used to wait the whole `verify_ms` of 2500 ms) and after 250 ms in an explicitly chosen `"fast"` (the `fast` that `batch` `fast: true` implies keeps the 1000 ms). `quiet_ms` sets the limit per call (at least 100 ms); `quiet_ms: 0` waits the whole `verify_ms` as before, for an action whose effect follows a silent pause. No early end with `fallback: "auto"`, for windows with child windows of another process (UWP frame host, WebView2) or without event hooks. `verify` also accepts `true` (`"full"`) and `false` (`"none"`).
- `batch` option `verify` (`"full"` | `"fast"` | `"events"` | `"none"` | boolean): default verify mode for every `act` step that does not set its own; takes precedence over `fast`.
- `act` `verify: "events"`: reads nothing from the window and only listens to the target program's own accessibility events (WinEvents) from just before the action. `effect: "reacted"` once a burst of events has settled for 40 ms, `effect: "silent"` when none arrived for 250 ms (and the window answers); `events` carries the count and `verified` stays `false`, because an event shows that the program answered, not what changed. Windows that open or close are still reported, and actions with a checkable target state (toggle, expand/collapse, select, set_value) still report `changed`/`unchanged` from that state. Default budget 1000 ms. A new child process is still waited for (`window_opened`/`process_started`). When the budget ends while the program does not answer, the result is `unchanged` with `busy: true` and a hint instead of `silent`. Falls back to `fast` (with `verify_note`) when no event hook is available or another process draws the window content; `events` itself never triggers `fallback: "auto"`, the `fast` it falls back to does.
- `batch` reuses a resolved selector: a step with the same selector and window as an earlier step takes that element without a new search while every step in between found that nothing happened (`unchanged`, `already`, `silent`, or a reading tool) and the element still matches, has a rectangle and its native window, if it or a near ancestor has one, is visible. A step that ended while the program did not answer (`busy`) also makes the next step search again. Any other outcome (also `sent` and `reacted`, where nobody looked) makes the next step search again, so a selector that became ambiguous is still reported. Selectors with `index`, `within`, `ref` or list rows are always searched again. `reuse_targets: false` switches it off.
- `screenshot` option `stable: true` to always compare two `PrintWindow` captures (`complete: true` without it means: one capture with content); timing breakdown `t` (`resolve`, `prep`, `grab`, `trim`, `capture`, `encode`, `base64`) in the result.
- `read` timing breakdown `t` (`web_roots`, `root`, `walk`, `render`).

### Changed
- `kraft.exe` and `kraftw.exe` are compiled ahead of time (NativeAOT) like `kraft-start.exe`. The package shrinks from about 200 files (75 MB installed) to three programs (21 MB installed, zip 9 MB instead of 35 MB). Measured on a 2-core Windows Server 2025 VM against the previous build of the same sources: first answer after process start in about 150 ms instead of 400 ms, working set 21 MB instead of 36 MB when idle and 46 MB instead of 74 MB after 230 calls, `read`/`act`/`screenshot` times unchanged (they are spent inside the target program). Tools, results and configuration are unchanged.
- UI Automation is called through hand-written COM bindings (`agent/UiaCom.cs`) instead of the NuGet package `Interop.UIAutomationClient`, whose interfaces need the COM interop of the .NET runtime. Extensions under `agent/ext/` keep compiling against the same type names; they must not rely on run-time code generation or `[ComImport]` interfaces.
- Building needs the C++ build tools (Visual Studio Build Tools, workload "Desktop development with C++") for all three programs, no longer only for the starter.
- The success line of `install.ps1` (console and `logs\install.log`) reports the SHA-256 of `bin\kraft.exe`; it used to report `kraft.dll`, which the package no longer contains.
- `read`, `find` and effect signatures batch the children of web content containers (`Document`, `Group`, `Pane`, `Custom`, `Header`, `ToolBar`, `Tab`, `StatusBar`) in one cached UIA call; the rendered tree is identical. A failed batch falls back to walking child by child, and a container that returns far more children than the walk shows (flat page, more than 4x `max_children`, at least 160) is walked child by child from then on.
- Leaf skipping now also covers menu items without a submenu (`ExpandCollapseState` LeafNode), title bar buttons and check/radio boxes inside web documents.
- `read` skips the per-cell UIA walk below the rows of a `SysListView32` list with more rows than the child limit; the rows keep their IDs and the cell texts come from the native row list (`[rows=N]`). New `read` option `cells: true` walks the cells as before. A 245-row Services list reads in about 1.3 s instead of hitting the 4 s time limit.
- `screenshot` with `PrintWindow` returns the first capture when it has content; only a blank (one-colour) capture is repeated until two agree. JPEG encoder lookup is cached and the output buffer is presized.
- Effect signatures read Win32 list views natively (row count, selection, and for the first 120 rows the check box state and the cell texts of up to 16 columns) instead of walking rows and cells through the UIA proxy, which cost about a second per signature in a management console window and cut longer lists off by time. Ticking a check box in such a list still counts as a change.
- In web content the signature of the element's surroundings is skipped when the window signature already saw the whole page.
- `verify: "full"`: the 350 ms grace after a content change (does the window close right after?) ends once the program has raised events since the action started, has then been quiet for 150 ms after the change was seen, and answers. A dialog that closes or opens later than that after a silent pause is reported as `changed`, not as `window_closed`/`window_opened`.
- Native list rows are read with one prepared set of item structures (one per column), written once per row instead of once per cell.
- Effect signatures inside `WaitEffect` are limited to the remaining verify budget (fast 400 ms, full 1200 ms per walk), and event-triggered re-checks keep a gap of at least the last signature's cost, so slow list providers no longer overrun `verify_ms`.

### Fixed
- `read`/`find` on a Chromium/Electron window that shows no web content while the display is off (Chromium treats the window as occluded): the display is woken once when the window is foreground or unobstructed and the desktop has not been composed for 5 s, then the read is repeated (`display_woken: true`).

## 0.10.3 (2026-12-18)

Single-instance `launch` handling, selector diagnostic hints, and UI Automation ergonomics.

### Added
- `launch` option `reuse_existing: true` (default `false`): returns a single already-open allowed top-level window of the same executable (full image path when known, otherwise process name; optionally narrowed by `wait_title`) immediately with `reused: true` without spawning (not registered for `kill`). Multiple matching windows return `window: null`, `reused: false`, and `existing_windows` without guessing.
- `launch` early-exit fast path: when the started process exits without a new window and stays exited for a 2 s grace period while an allowed window of the same executable is already open, `launch` returns immediately instead of waiting the full timeout (`window: null`, `exited: true`, and `existing_window`/`existing_windows` by default; `reused: true` and `handed_off: true` when `reuse_existing: true` and a single match exists).
- Diagnostic hints `aid_matches` (up to 3 exact case-insensitive `aid` matches, same role first) and `closest` (up to 2 token-similar elements of the same role, using exact and >=4-character prefix matching) on empty `find` results and `not_found` errors for `name`/`name_contains` selectors without `aid`. Collected from the existing Stage-1 `crSearch` walk with no extra UIA queries (and only near the end of `Ready` retries); `count: 0` and `not_found` semantics remain unchanged.
- `RangeValuePattern` support in `act set_value` for numeric controls without a writable `ValuePattern` (invariant-culture parsing, bounds check, `read_only` handling).
- `invokable_ancestor` hint on non-interactive `find` hits (such as `Text` or `Image`) inside a clickable or selectable control.
- `minimized: true` and a hint on empty `find` results and `not_found` errors when the target window is minimized.
- `wait` and `wait.any` fail fast on permanent selector errors (`ambiguous_within`, `bad_args`, `not_allowed`) instead of polling until timeout.

## 0.10.2 (2026-12-17)

Dialog notification, read-only field, blank capture and menu wait fixes.

### Fixed
- Win32 and WinForms combo box selection (`select`/`set_value`) now posts `CBN_SELENDOK` and `CBN_CLOSEUP` after `CBN_SELCHANGE` so dialogs relying on `ON_CBN_SELENDOK` or WinForms `SelectionChangeCommitted` enable dependent fields and update their state.
- `set_value` and `type` now reject read-only Win32/WinForms edit and rich-edit controls (`ES_READONLY`) and read-only `ValuePattern` controls with `read_only` instead of overwriting them via `WM_SETTEXT` or reporting `no_pattern`.
- Full-window `printwindow` captures now detect white (e.g. WPF in a disconnected session) and arbitrary solid-color client areas in addition to black ones (`complete: false`), fixing BGR channel ordering when reporting uniform colors.
- Menu verification now checks menu-owner responsiveness even when popup dismissal consumes most of the initial verification window, and extends busy-owner waiting and child-process tracking to UIA menu bar commands (`UiaMenuPath`).
- `install/deploy.sh` now fails early with a clear message when `dist/cua-kraft-<version>.zip` or its `.sha256` file has not been built yet.

## 0.10.1 (2026-12-17)

Hot-path UI Automation, window-polling, menu, multi-selector and capture performance improvements.

### Changed
- Lean UI Automation cache requests for searches (6 properties), signatures (8–10 properties) and layout labels (4 properties) instead of fetching all 25 properties on every visited node; removed unused `HasLegacy` property from the full cache and read cached `NativeWindowHandle`/`RuntimeId` and `HasInvoke` instead of redundant live COM calls.
- Batched direct-child UIA caching (`TreeScope_Children` with `ControlViewCondition`) on safe UI containers plus leaf-control skipping in `Walk()`, and a direct Win32 `EnumChildWindows`/`GetDlgCtrlID` fast-path for numeric `aid` selectors in `Search()` and `MultiSearch()`.
- `Search` no longer descends into lists/tables (or scrollbars) on the first pass for `Edit`, `CheckBox`, `Text`, `Image` or `Hyperlink` targets (only `ListItem`, `DataItem`, `HeaderItem` skip stage 1; stage 2 still searches inside lists when stage 1 finds nothing), and `NativeRow` reads only column 0 (`cols: 1`).
- Direct HWND lookup in `Wins.Resolve`, per-process `Wins.ForPid` for popups/blocking checks, incremental `Wins.PollDiff` inside `WaitEffect`/`wait.any`/`launch`, cheap metadata filtering before `Allowed` evaluation, and a shared 500 ms process-tree snapshot cache for `allow_children` / `ParentPids`.
- Lower per-action overhead in `act` and `batch`: skipped unused child-process snapshots on input/toggle/select steps, skipped `Wins.All()`/target cache refresh in `verify: "none"`, immediate state checks in `WaitEffect` for synchronous/already-polled Win32 controls, lazy window tracking between `batch` steps, fast mode for trailing `set_value`/`type` in `fast: true` batches, and single-read combo box selection.
- Single-pass multi-selector UIA walks in `verify` and `wait.any` (with early stop on first positive match in `wait.any`), faster `menu` opening on WinForms/WPF menu bars (handing off to UIA navigation after `Expand` or `Invoke` as soon as opened instead of waiting 1.5–6 s for classic `#32768` popups, plus window-signature verification in `UiaMenuPath`), scroll-percent checks in `read collect`, and direct in-memory bitmap capture for `record` (avoiding PNG/Base64 encode/decode roundtrips) with `LockBits` black-client sampling.

## 0.10.0 (2026-12-17)

Faster multi-step GUI operation with fewer roundtrips and lower per-action overhead.

### Added
- Native MCP tool `batch`: executes 1 to 50 core steps (`act`, `wait`, `verify`, `menu`, `read`, `find`, `close`, `launch`, `kill`, `windows`) in one call on the machine with a shared default `window`, `"window": "opened"` for newly opened dialogs, `follow_window` (default `true`) for wizards that replace their HWND (`replaced_by`), `fast: true` for intermediate `act` steps, and optional `after_read`. Active `record` sessions continue to record each step individually; `kraft-call.py <host> batch '{...}'` invokes this tool in one RPC while `batch '[...]'` keeps the client-side multi-RPC mode.
- `after_read` (`"auto"` | `"diff"` | `"tree"` | `"compact"`) on `act`, `menu`, `launch`, `wait` and `batch`: returns the post-action window state (or newly opened dialog) with fresh IDs directly in `after` (or `windows_after` when the window closed). `"auto"` returns a diff for small updates and automatically switches to a full tree on major page turns (>= 60 % new/changed nodes).
- `read` option `compact: true`: omits empty layout containers (`Pane`, `Group`, `Image`, `TitleBar`, ...) and flattens depth while keeping interactive controls, values, layout labels and non-empty `Text`.
- `act` option `verify` (`"full"` | `"fast"` | `"none"`): `"fast"` skips the post-change close-grace pause and outside-field `reacted` polling on `set_value`/`type`; `"none"` fires and returns immediately (`effect: "sent"`).
- `wait` options `any` (1 to 20 conditions: `element` with optional `gone`/`enabled`, `window_opened`, `window_closed`, `changed`) and `enabled` on single-element waits, eliminating polling loops on progress screens and wizards.
- Flexible allowlist modes in `config.json` (default unchanged: strict allowlist):
  - `allow_all: true` (core-only) enables blocklist mode for lab/test VMs; `launch` stays separately restricted.
  - `deny` (in `config.json` and additive in `config.d` profiles) blocks process names or wildcard patterns with highest precedence over `allow`, `allow_paths`, `allow_children` and `allow_all` (reported as reason `denied` in `windows.hidden` and `not_allowed`).
  - `allow_children: true` (core-only) automatically allows descendants (up to depth 4) of allowed or `launch`-started processes (such as temp child setups unpacked by an installer), unless denied.
  - Wildcard patterns (`*`, `?`) in `allow` (requiring at least 2 literal characters before the extension, e.g. `*setup*.exe`, `unins*.exe`, `is-*.tmp`).

### Changed
- Adaptive polling intervals in `WaitEffect`, `Ready` and `wait` start faster for responsive Win32 dialogs and back off gradually; the post-change close-grace window is shortened from 600 ms to 350 ms in full mode (0 ms in fast mode).
- WinForms edit fields (`WindowsForms10.EDIT.*`), combo boxes (`WindowsForms10.COMBOBOX.*`) and check/radio buttons (`WindowsForms10.BUTTON.*`) now use the fast native Win32 message paths (`WM_SETTEXT`/`WM_CHAR`, `CB_SETCURSEL`, `BM_CLICK`) instead of slow 1–2 s UI Automation pattern calls.
- MCP server instructions now recommend `read`/`after_read`, `batch` and `wait` over screenshot loops.

## 0.9.8 (2026-12-17)

### Fixed
- Menu commands now wait for delayed dialogs while the calling window is busy. Explicit verification time limits still apply.
- WinForms menu bar commands no longer report their own drop-down menus as new dialogs.
- A timed-out retry preserves the last confirmed disabled state of a control.

## 0.9.7 (2026-12-17)

### Fixed
- Window listings flag higher-integrity windows consistently with read access checks.
- Automatic window capture uses PrintWindow in disconnected sessions.
- Full-window PrintWindow captures warn when the sampled client area is black despite a painted frame.

## 0.9.6 (2026-12-16)

### Fixed
- `menu` with `context` in a WinForms list: programs with the newer WinForms accessibility add a row to the selection instead of replacing
  it. The other rows are now deselected; before, 0.9.5 refused the menu after the second call (`menu_not_opened`, nothing executed).
- The open context menu is also recognized when its root element is a ToolBar (seen with the same accessibility in PowerShell).

## 0.9.5 (2026-12-16)

### Fixed
- `menu` with `context` recognizes the context menus of WinForms programs (ContextMenuStrip) and their submenus: they are untitled windows
  of a WinForms class, so the open menu was reported as `menu_not_opened`. A path that ends at a submenu lists its entries.
- `menu` with `context` in a WinForms list, table or tree selects the row first, as the only one, also when `context` is a text cell of it.
  If that fails, no menu is opened, because the command could act on other rows.
- The fallback right click on a row wider than its control hits the visible part of the row.

## 0.9.4 (2026-12-16)

### Fixed
- `menu` opens Win32 menu bar entries without a unique mnemonic natively too (menu mode plus arrow keys). They went through UI
  Automation, which failed on 32-bit MFC programs with `element_gone` or `menu_not_opened` (measured: 0 of 12 before, 22 of 22
  now, about 0.2 s each).

## 0.9.3 (2026-12-15)

### Added
- `read` with `collect` (role of the rows) and `within`: scrolls a virtualized list from the first to the last row and returns all
  rows in order (`rows`, `gaps`), instead of only the rendered ones.
- `screenshot` with `restore: true` takes an image of a minimized window (restored without activating, minimized again).
- `screenshot desktop` wakes a display that was not drawn for over 120 s and takes a fresh image (`screen_refreshed`);
  `kraft-call.py` prints a warning to stderr when the image may still be old.
- `launch` returns once the window answers UI Automation (at most 10 s, otherwise `uia_ready: false`), and accepts as `path` the
  program of a named launch entry. A refused path lists the names that can be started (`allowed`).

### Changed
- An element that is still there unchanged keeps its ID across full reads, so IDs from an earlier `read` stay usable.
- `read` without `max_children` shows up to 200 direct children of Win32 windows and dialogs (the tab control of a property
  sheet was cut off after 40); nodes with more children now give `truncated: "children"`.
- `find` reports `truncated: "max"` when more elements match than `max` (also accepted as `max_results`).
- The lock on a window after a timed-out call (`window_cooldown`) ends as soon as the program answers again; `act` waits for it within
  `timeout_ms`, the error carries `retry_after_s`.
- A `launch` name defined twice in `config.json`/`config.d` no longer stops the agent: the first definition stays, a different second
  one is reported as `launch_ignored` by `windows` and in the log.
- `hotkey` with a modifier sent in the background to a Firefox-based window is refused (`background_unavailable`): the browser types the
  plain letter instead.

### Fixed
- `invoke` on an expanded element without Invoke pattern (web button with `aria-expanded`) collapses it instead of failing with `error`.
- `invoke` in a web page checks the surroundings of the button too: a switch deep in a large page was reported as `unchanged` although
  it worked.
- `kraft-call.py`: remarks of the agent (unreadable configuration file) go into `notes`; `result` keeps its shape (it became a list).
- `kraft-call.py`: with `KRAFT_HOSTS` the session daemon is separate from the one of the default hosts file (two instances under the
  same host name shared one connection).

## 0.9.2 (2026-12-14)

### Added
- `act` `type` on a console window (Windows Terminal or classic console) without `target` writes the text into the console
  input buffer of the program in it (answer "Press Enter" / yes/no prompts); result `typed_console` with `console_tail`.
  With several consoles open pass `pid`: in Windows Terminal the only allowed console program of the session is taken otherwise.
- `screenshot desktop` reports `screen_stale_possible` with `compose_age_s` when DWM has not drawn the desktop for over 120 s
  although the session is active (VM console nobody views).

## 0.9.1 (2026-12-14)

### Added
- `window_not_found` for a window that the program replaced by a new one with the same title names it (`replaced_by`) and the
  `{process, title}` selector that is resolved again on every call.

## 0.9.0 (2026-12-14)

### Added
- `allow_paths`: allow programs by fixed folder and file name pattern (`**` only below a fixed stem), only while the files
  and folders cannot be changed by normal users (checked on load and before every start); `launch {"path"}` for rules with
  `launch: true`. See CUSTOMIZING.md.
- Configuration files are read again before a call when they changed (no agent restart).
- `launch` option `wait_title`: wait until the new window's title contains a text (browser page loaded).
- `read`/`find` on a browser window without web content report `web_content: "none"` and the occlusion hint.
- Forwarded input tools aimed at a Remote Desktop window (mstsc.exe) get a hint on what reaches the remote session.

### Fixed
- `Stop-ScheduledTask` now ends the agent: the starter keeps it in a job object (programs started by `launch` stay).
- The bridge reports `no_interactive_session` at once when the account has no desktop session, instead of a timeout.
- Long MMC lists (services, event log): selectors with role `DataItem` now use the native list view row lookup like `ListItem`
  (also without `within` and without a name); the row element is found via its AutomationId or, if the proxy has none, via
  `LVM_ENSUREVISIBLE` and the element at the row point. Before, `find`/`act` walked ~280 rows element by element and hit the 5 s limit.
  If the list exposes no UI Automation rows at all (MMC on Server 2022), `find` lists the rows natively at once and `act select`,
  `verify`, `wait` take them natively without searching first (measured: `find` 5.3 s → 0.6 s, `act select` 10.4 s → 0.5 s).

### Added
- `act` action `click`: mouse messages (`WM_LBUTTONDOWN`/`UP`) to the window under the element's centre, without moving the real
  mouse or changing the foreground, for buttons that ignore `invoke`. An `invoke` without effect on a Win32 button suggests it.

### Fixed
- `act` `select` with `value` on a Win32 combo box (no SelectionItem pattern) chooses the entry like `set_value`.
- A name selector that also matches a title bar button (e.g. `Close`) takes the single match outside the title bar; remaining
  ambiguity lists the candidates with `aid` and `in_title_bar`.

## 0.8.0 (2026-12-13)

### Added
- `read` returns a `snapshot` ID; `read` with `since` (a snapshot ID or `latest`) returns only the changes (`+` new, `~` changed,
  `-` removed, or `no change since sN`). Unchanged and changed elements keep their IDs. See `docs/TOOLS.md`.
- Tool `verify`: checks a list of conditions (`exists`, `value`, `value_contains`, `name`, `enabled`, `toggle`, `selected`,
  `focused`, `window_open`, `window_closed`) in one call, optionally waiting up to `wait_ms`; values of password fields are
  never compared. `kraft-call.py batch` stops at a `verify` with `ok:false` and a single call exits with 1.
- Action recorder, tool `record` (`start`, `stop`, `status`, `list`): every `act`, `menu`, `close`, `launch` and `kill`
  becomes a step with an image of the window before (target element framed and numbered) and after, a caption in English
  or German, effect, timing and errors; every `verify` becomes a step with the after image and its checks; changing Cua Driver calls are listed as text-only steps. The report
  (`index.html`, light and dark, step navigation), `steps.md` and `steps.json` are rewritten after every step in
  `<root>\recordings\<session>` (readable only by the agent's account, SYSTEM and Administrators) and a running
  recording continues after an agent restart. Secret input is never written as text and its field is blacked out in the
  after image and every later image while its window exists. Config switch `recording` (default true).
- `kraft-call.py <host> record-fetch <session|latest|current> [<dir>]` copies a recording to the controller via scp.
- `install/update-cua-driver.ps1 -User <account> [-Version latest|x.y.z] [-Check] [-Rollback]` (elevated): updates the
  Cua Driver installation kraft forwards to; checks SHA256SUMS and the Authenticode signature, switches the `current`
  junction, turns telemetry off and restarts the account's driver task; `-Rollback` returns to the previous release.

### Documentation
- Background typing and scrolling in Chromium: use Cua Driver's `type_text`/`scroll` (0.75.4 / 0.74.2 and later) through
  passthrough.

## 0.7.1 (2026-12-10)

Security fixes. 0.7.0 was never released as a package; this release contains its changes as well.

### Fixed
- Agent log: a secret handed over with `kraft-call.py --secret-stdin <field>` under a field name other than the six
  known ones (e.g. `pin`, `token`) was written to `logs/agent.log` in plain text. Now every string in arguments marked
  `"secret": true` is masked whatever its field name (except `tool`/`action`), and the value itself is replaced
  wherever else it appears in the log line, including exception texts. `kraft-call.py` matches the known field names
  case-insensitively and masks the stdin value wherever it appears in the logged arguments.
- Passthrough: the process serving the `cua-driver` pipe was recognised by its file name only. Now its full path must
  be the expected installation (`upstream_path`, default `%LOCALAPPDATA%\Programs\Cua\cua-driver\bin\cua-driver.exe`),
  it must run elevated under the agent's own account, and the file must carry a valid signature
  (`upstream_allow_unsigned` accepts unsigned builds; an invalid signature is never accepted).
- `kill`: the agent kept only the pid of a process started by `launch`. If the start time could not be read at launch,
  `kill` ended whatever process had that pid by then. Now the process handle from `launch` stays open until `kill` (so
  Windows cannot reuse the pid) and the kill goes through that handle; without handle and start time it is refused.
- Installer: failed `icacls` calls were ignored (`install.ps1`, `install-local.ps1`, `deploy.sh`), so an installation
  could continue with an unsecured program folder. Every call is checked now; the installation stops with the reason.

### Changed
- The agent task starts `bin\kraft-start.exe` (native starter, NativeAOT) instead of `wscript.exe start-agent.vbs`
  (VBScript is being removed from Windows). It strips the same runtime variables. Building it needs the C++ build
  tools on the build machine. `install.ps1` no longer takes `-Starter`/`-StarterSha256`.
- The build writes `cua-kraft.zip.sha256` itself; `build-remote.sh` checks it against the downloaded zip.

## 0.7.0 (2026-12-09)

Fixes for findings from real use (30.11. to 09.12.2026).

### Added
- `act` effect `dialog_opened`: an `invoke` or `toggle` in web content (Edge, Chrome, Electron apps) that opens a dialog
  element inside the page (a confirmation such as "Turn on ...?") reports it with its name and `dialog.buttons` (IDs for the
  next `act`) instead of `unchanged`.
- `act` effect `clipboard_changed`: a button that only copies to the clipboard was reported as `unchanged` with "do not
  blindly repeat". The clipboard content is not read.
- `windows` lists hidden windows per process (`hidden`: process, window count, reason `not_in_allowlist` or
  `other_account_or_higher_integrity`, never titles); `not_allowed` errors carry the reason. A process of another account
  or at a higher integrity level (e.g. SYSTEM) cannot be operated even when allowed (UIPI).
- `read` on a Win32 list view whose UIA rows are cut by `max_children`: all rows are added natively with the real number
  (`rows_total`); before, 38 of 113 rows were shown without any notice.
- `not_found` names the selected tab of Win32 tab controls (`active_tab`): the field may be on another tab.
- `find` accepts `query` as an alias of `target`.

### Fixed
- `act` on a window disabled by a message box or dialog of the program answers `blocked` with `blocking_windows`
  (before: `uia_error 0x80040200` for `invoke`).
- `act` on a program that is busy for a moment (writing a file after a button) waits up to `timeout_ms` instead of
  failing at once with `app_hung` (`waited_hung_ms` in the result).
- `act invoke` on a dialog button by name when the program does not answer UIA at all (a modal dialog from a click of an
  earlier agent process): the button is clicked natively after a 1.5 s probe instead of searching until the time limit
  (13.4 s before).
- `set_value` on a rich edit control: written like a keystroke and read back with `WM_GETTEXT` (line breaks
  normalised). Before, `Value.SetValue` activated the window and the control's Value kept the old text, so a successful
  write was reported as `unchanged`.
- `find` of a list view row by name (`role: ListItem`) without `within` reads the row texts natively first; the UIA walk
  through a list with 113 rows ran out of time with 0 matches.
- Process names that cannot be read via OpenProcess (SYSTEM, other account, higher integrity) come from the process
  snapshot instead of `?`, so allowing such a process by name works; a vanished pid shows `?(exited)` (e.g. in
  `hidden_opened` for a short-lived installer).
- Pass-through tools no longer receive kraft's own `secret` flag (the upstream driver rejected it as an unknown argument).
- `screenshot` of a window falls back to PrintWindow when the screen BitBlt fails (`method_fallback`,
  `method_fallback_reason`); a failing capture reports the session connect state. `screenshot {"desktop":true}` adds
  `screen_stale_possible` and a hint when the session is not active (disconnected, console display off).

### Tests
- `tests/live/befunde_070.py` (test window: list view rows, native row search, clipboard button, busy window, rich edit,
  modal box, active tab) and `tests/live/web_dialog.py` with `web_dialog.html` (dialogs in web content).

## 0.6.9 (2026-12-04)

Fixes from a code review (50 narrow reviewers, each finding checked against the code).

### Fixed
- List view and tree rectangle queries (used for posted clicks) freed their buffer in the other program even when the
  message had timed out; a late reply could then write into freed memory of that program. The buffer is now kept
  (a deliberate small leak) unless the message was delivered.
- Message timeouts were read as the result 0: a hung list looked empty, and a menu entry that was not highlighted could
  still be confirmed with Enter. `read` now says when a list did not answer, and `menu` stops with `hung` (nothing chosen).
- `act`: a single match from a search that was cut off by time is marked `"unique": "not confirmed ..."` in `target`.
  Rows that only exist natively (no UIA rows) are selected like the keyboard, as other list rows are, and are reported
  `verified` only when the program was told; several native rows with the same name give `ambiguous_target` instead of
  silently the first one.
- `wait` with `gone: true` and an `element`: met (`window_gone`) when the whole window is gone (it ran into
  `wait_timeout` before), and no longer met by a search that was cut off by time.
- `menu`: a command in the middle of a path is refused with `bad_args` instead of executed in classic Win32 menus read
  through UI Automation. In XAML menus (Windows 11 context menu, WinUI apps) real submenus such as "Open with" also open
  only by Invoke, so an entry is still invoked there; if no submenu opens, `menu_not_opened` now says so (`invoked`).
- `kill`: a launched process that has exited answers `killed: false` with the reason, and a pid now used by another
  process is never killed (start time check). Before, an exited pid reported `killed: true`.
- `kraft-call.py`: a log folder that cannot be written no longer turns a successful call into exit 1.
- `install-local.ps1` refuses an elevated session of an account without its own desktop (a separate admin account
  entered at the UAC prompt), which would have installed an agent that never runs; an unsafe existing base folder
  (e.g. a normal `C:\Tools`) now prints how to fix it (`-BaseDir`).
- Extensions in subfolders of `agent/ext` were missing from `kraftw.exe` (the actual agent) and from
  `build-remote.sh` uploads.
- Privacy check: a private pattern list saved with a BOM hid its first pattern; the local pre-push hook now gets
  `binary-allowlist.txt` (rerun `ci/install-pre-push.sh`); CI artifact names work for branches with `/`.

### Changed
- `Uia.cs` is split into `Uia.cs`, `UiaAct.cs`, `UiaMenu.cs` and `UiaWait.cs` (same partial class, code moved unchanged).
- Docs: `build.ps1 -Root .`, what applies without `config.json`, the security model now names `screenshot` with
  `desktop:true` (whole screen, on by default, `"desktop_capture": false` switches it off), and pull requests from forks
  fail the privacy check by design.

## 0.6.8 (2026-12-03)

### Fixed
- `launch` found no window for programs that hand their window to another process (Notepad and Calculator from the
  Store, Settings, File Explorer, a running Edge) and waited until its time limit (30 s by default). It now takes the
  single new, unowned, titled window of an allowed process once the started process has exited or after 1 s, and marks
  the result `handed_off` (`kill` still only knows the started process).
- `menu` did not open WinUI menus: Notepad's menu bar (`["File", "Save as"]` gave `menu_not_opened`) and the Windows 11
  context menu in File Explorer. Popup windows of XAML apps that hold a menu now count as menus, their entries are read
  through UI Automation (including the command buttons on top of the Windows 11 context menu).
- `act toggle`/`set_toggle` on a web checkbox (Edge) reported `unchanged` and left it unchecked: Chromium applies Toggle
  asynchronously and kraft toggled again while the state still read the old value. It now toggles once and waits for
  the state to move before another step.
- `act set_value` on File Explorer's Name cell reported `unchanged` although the file was renamed (the row is rebuilt,
  the old element keeps the old value). If the field does not read back the value but the window changed, the effect is
  `changed` with a `value_check` note.

## 0.6.7 (2026-12-03)

### Fixed
- `kraft version` and the MCP `serverInfo` reported 0.6.5 in 0.6.6: the version now comes from the project file, and
  CI fails when the packaged `kraft.exe` reports another version than the project files.

## 0.6.6 (2026-12-03)

### Added
- `install/install-local.ps1`: install from a release package on the same Windows machine, without a Linux
  controller. Same base folder check as `install/deploy.sh`; the package copy in the admin-only folder is verified
  against the required `-Sha256`, and `install.ps1` and `start-agent.vbs` are taken from that verified copy (the script
  itself and `safe-base.ps1` run from the extracted folder, so check the zip before extracting). The package now
  contains `install/`. README quick start for one Windows PC and an MCP client (local SSH logon with a key restricted
  to `kraft.exe bridge`), uninstall steps, and measured numbers against Cua Driver's accessibility tree.

### Repository
- Public repository guard: CI job "privacy check" (`ci/privacy_check.py`, required) and a pre-push hook
  (`ci/pre-push`, `ci/install-pre-push.sh`) check diffs, commit messages, authors, branch names and PR texts against
  generic rules and a private pattern list kept outside the repository; findings name only location and rule.
- CI runs on every PR, also documentation-only ones (its checks are required). `docs/CONTRIBUTING.md`: linear
  history, core changes from a customization branch only by cherry-pick.
- PRs are merged by rebase only. Commits that GitHub creates when merging carry the merging account's commit mail,
  so that account must keep its mail private in its GitHub settings; the push check on `main` reports any other mail.
- Privacy check: PR title, body and branch are read from the event file (not printed by the step header), file
  names that hit a rule are shown as a hash, the history must start at the public root commit, and every push to
  any branch or tag is checked as well.

## 0.6.5 (2026-12-02)

Preparation for the public repository; no change in behaviour.

### Changed
- Unit test data and two code comments that named a specific program are now in English or neutral; the live
  tests keep the German Windows dialog names they need (`Netzlaufwerk verbinden`, `Nein`).

## 0.6.4 (2026-12-01)

### Fixed
- `act invoke` on a WinForms button whose click opens a modal dialog (MessageBox) no longer blocks the program for UIA.
  UIA Invoke runs a WinForms click handler inside the UIA call; with a modal dialog the call does not return until the
  dialog is closed, and meanwhile every UIA access to the process timed out (`read` and `act` on the dialog and on the
  main window: `uia_timeout`, then `window_cooldown`), and the click itself was reported as `effect: unchanged`.
  Measured on a WinForms restart tool with a Yes/No confirmation: 0.6.3 `unchanged` after 8.2 s, the box could only be
  listed with `native:true`; 0.6.4 `window_opened` after 0.4 to 1.3 s, the box reads in 0.1 s by UIA and "No" closes it
  in 0.2 s. WinForms push buttons (UIA role Button, class `WindowsForms10.BUTTON.*`) are now clicked like Win32 push
  buttons: `WM_COMMAND(BN_CLICKED)` posted to the parent (WinForms reflects it to the button's click handler).
  `method:"invoke"` still forces UIA Invoke.

### Added
- `pending_call` in `act invoke`: the program had not returned from a UIA click after about 2 s (modal dialog). While
  the call runs, or after the UIA client gave up on it while a window that the click opened is still open, `read` on a
  window of that program returns the Win32 view at once instead of waiting for a timeout, and `act invoke` on a dialog
  push button goes without UIA. A call that returns normally releases the program at once.
- `act invoke` without UIA on a dialog push button (target `name`, `name_contains`, `aid` = control ID, optional
  `role: Button`; exactly one match): when UIA to the program is blocked (`pending_call`), times out (`uia_timeout`) or
  the window is in its 60 s cooldown (`window_cooldown`). Clicked with `WM_COMMAND(BN_CLICKED)`, verified by windows
  opening/closing; the result has `native: true` and `native_reason`. Buttons in a window that a modal dialog disables
  (the owner of the box) are refused with `blocked` on this path and on the `WM_COMMAND` path (a posted click would
  otherwise reach them through the dialog's message loop and run the handler a second time). Without UIA, an owner-drawn
  WinForms check box cannot be told from a push button.

## 0.6.3 (2026-11-30)

### Fixed
- `screenshot` of a window: no black lines at the left, right and bottom edge any more. The thin border Windows (DWM)
  draws around classic windows is not part of PrintWindow's image and came back as pure black (measured on an MFC window:
  966x754, left/right line 96 %, bottom line 100 % black; on screen the same line is gray). Such edge lines (at least 60 %
  black, at most 3 lines, the next line inwards clearly brighter) are trimmed for both methods; black is checked as
  near-black (channels <= 40, the border of a Windows 11 dark theme) and as exactly 0 (PrintWindow's unpainted border
  next to dark content such as Windows Terminal), the larger trim per side wins; the result names them in
  `border_trimmed` [left, top, right, bottom] and `rect` shrinks with them (image point -> screen stays exact). Black areas
  that continue inwards (consoles, dark themes) are content and stay. `region` is relative to the trimmed image.
  For a DPI-virtualized window the lines are found in the logical image before scaling (otherwise a dark gray line would
  stay).
  Live test `tests/live/window_border.py` (edge lines, size and alignment printwindow against screen).

## 0.6.2 (2026-11-27)

Gaps from a test run in older MFC/Win32 programs (32-bit) that cost the most time: date pickers, list selections and
tabs the program did not notice, menus that failed right after a dialog closed, hidden windows of helper programs.

### Added
- `set_value` on a date/time picker (`SysDateTimePick32`): `yyyy-MM-dd` or `dd.MM.yyyy`, optionally with `HH:mm[:ss]`,
  or only `HH:mm[:ss]` (`date_value` in the result). The value is set with `DTM_SETSYSTEMTIME`, then arrow keys make the
  control itself send `DTN_DATETIMECHANGE` (Windows refuses `WM_NOTIFY` from another process: access denied). If the
  keys cannot end exactly on the value (day 29 to 31 with the month field selected, range limit), the result is
  `notified: false` and `effect: unverifiable`, never a success. Before: no way at all (no Value pattern).
- `hidden_opened` in `act` and `menu`: processes outside the allowlist whose windows appeared during the action (names
  and counts only), with a hint. Before: e.g. a "save print output" dialog of a helper program stayed unnoticed.
- `select` with `within` on a Win32 list box (`ListBox`): all rows are searched natively (`LB_SETCURSEL` +
  `LBN_SELCHANGE`), also with thousands of rows; disabled lists, open modal boxes and owner-drawn lists without texts
  take the normal path. Before: `not_found (search truncated: time)` with 1990 rows.
- `read` with `native:true`: Win32 child windows (class, control ID, text, combo entries) without UIA, for windows
  whose UIA provider hangs (`uia_timeout`, `window_cooldown` point to it).
- `invoke` that starts a program waits up to `late_window_ms` (default 12000) for its window (`window_opened`, field
  `started`) instead of reporting `unchanged`; `menu` waits 12 s instead of 8 s.
- `menu`: a path ending at a submenu lists its entries (before: `menu_closed`).

### Changed
- `select` on a list view row works like an arrow key: focus to the neighbouring row, then Down/Up posted with scan code;
  the list selects the row and the program reacts as to a key press (fallback `LVM_SETITEMSTATE`, never while the
  posted key is still pending in a busy program). Before: a detail view stayed on the previous row. A row that is already the only selected one gives `already`.
- `select` on a tab of a tab control outside a property sheet uses `TCM_SETCURFOCUS` (the dialog gets
  `TCN_SELCHANGING`/`TCN_SELCHANGE`); `PSM_SETCURSEL` only for real property sheets (tab control ID 0x3020). Before:
  tab highlighted, page unchanged.
- Win32 menu bars open natively with `WM_SYSCOMMAND SC_KEYMENU` and the item's mnemonic when it is unique
  (`method:"uia"` forces the old way; without a popup the UIA way follows). The first `menu` call right after a dialog
  of the program closed failed with `element_gone` (UIA 0x80040201, 7 times in one test run); the retry now waits
  1.5 s instead of 0.4 s. After the menu closed, `menu` watches 1.5 s (with `verify_ms` up to that time) for a dialog.
- Context menus: after `WM_CONTEXTMENU` a right click on the element is posted (programs that react only to
  `NM_RCLICK`); `ShowContextMenu` and the other ways follow as before.
- `set_value` on a combo box with an edit field: text equal to an entry chooses the entry like the keyboard
  (`CB_SETCURSEL` + `CBN_SELCHANGE`, `in_list: true`); other text is written as before (`in_list: false`, `items_count`).
- Selection lists: `not_found` lists up to 500 entries and their `count` (before 40 and `more`, which was read as "the
  list ends at 39"); `find` reports `items_count`, `read` shows all entries natively.
- `act` waits for a disabled target up to `timeout_ms`, now up to 120000 (before 30000); the error says so.

### Tests
- Live test `tests/live/befunde_062.py` (17 checks) with new controls in `win32_testwindow.ps1` (date/time pickers,
  tab control, combo boxes, list view that reacts only to user input, list box with 2000 rows, delayed button, late
  window, slow dialog); the window now fits a 1024x768 screen. `lists_combo_menu.py`: `within` with `role` (a time picker
  brings its own up/down control with ID 1000). Unit tests for date/time parsing and mnemonics (39).

## 0.6.1 (2026-11-26)

### Changed
- `close` on a dialog without a Cancel button (Yes/No message box) gives the error `close_refused` with the dialog's
  `buttons`; kraft does not choose a button itself. Before: `effect: unchanged` with a hint about a confirmation prompt
  (the dialog manager ignores `WM_CLOSE` there, the close box is greyed).
- `launch` starts programs in their own folder (result field `working_dir`), never inside kraft's installation,
  otherwise in System32. Before: always System32; an older program then reported missing write access at start.
- Drop-down lists: exactly the same text wins; entries that differ only in case or spaces give `ambiguous_target`
  (before: `CB_FINDSTRINGEXACT`, case-insensitive, first hit).
- Native row search in a `within` list view stops after the matches it needs and on the deadline; lists with more
  than 5000 rows use the UIA search (complete ambiguity check).
- `find`: the caption (`label`) is read once per parent element and only while time is left.
- The short second look in the effect check also counts windows of programs the window's process started.

### Added
- Live test: `select` in the separate `ComboLBox` window of an open drop-down list, `close` on a Yes/No box
  (18 checks); unit tests for drop-down text matching and the launch folder.

## 0.6.0 (2026-11-25)

Gaps found in real use in an older MFC program (32-bit, Win32 list views, drop-down lists, menu bar). One of them led to
an unintended action: a row was "not found", a follow-up command then hit the row that was still selected.

### Added
- `within` must name exactly one element: several matches give `ambiguous_within` with candidates (before: plain
  `ambiguous_target`, not distinguishable from the target). A missing scope gives `not_found` with `missing: "within"`.
  `not_found` inside a scope names the scope (`within`) and, for list views, the rows and what is selected now
  (`list.selected`). A single scope match from a search cut off by time is not used (`not_found` with `unconfirmed: true`;
  `act`/`menu` retry with all remaining time).
- `act select` on a list view row reports `list.selected` (rows selected after the action).
- `menu` with only a menu name returns its entries (`effect: menu_opened`, `items` with name, shortcut, enabled,
  submenu, id) and closes the menu again (`keep_open: true` leaves it open); it only expands, never invokes. Before:
  `unchanged` with the menu open.
- `menu` error `blocked` with `blocking_windows` when the window is disabled by a message box or dialog of the same
  program; `menu_not_opened` also lists windows the program owns.
- `find` with `rects: true` returns `rect`; input fields (Edit, ComboBox, Spinner) whose UIA name differs from the
  caption left of (or directly above) them carry `label`; `read` appends `label="…"` to such fields.
- New effects: `value_set` (set_value/type: value in the Win32 field, nothing outside the field reacted; before 0.6.0
  this was `unchanged` with `value_set: true`) and `process_started` (menu command started a program that has no window
  yet).
- Live test `tests/live/lists_combo_menu.py` with the Win32 test window `tests/live/win32_testwindow.ps1` (16 checks,
  run it with the 32-bit PowerShell); unit tests `DecideTests` for the decisions behind the fixes.

### Changed
- `set_value` on a Win32 drop-down list (ComboBox, `CBS_DROPDOWNLIST`) chooses the entry with exactly this text like the
  keyboard: `CB_SETCURSEL` + `CBN_SELCHANGE` to the parent. Before: `Value.SetValue` changed only the display, the
  program kept the old entry. No prefix match; an unknown text gives `not_found` with the entries (`available`).
- `act select` on an entry of a combo box list (also the separate `ComboLBox` window of an open list) closes the list
  and chooses the entry the same way (before: only the highlight moved, the field stayed empty).
- `reacted` ignores the written field itself (its list items, edit part, selection state).
- Row search with `within` on a Win32 list view reads the rows natively and checks all of them (fast, complete
  ambiguity check); 32-bit (WOW64) target processes are supported for native list rows.
- Search budget: the `within` scope gets its own share of each attempt; an attempt cut off by time gives the next
  attempt all remaining time (before: fixed 4 s per attempt, shared with the scope search).
- `menu`: windows of a program the menu command started (child process) count as `window_opened`, kraft waits up to
  8 s for them; a leftover menu window after the command is closed. One retry when UIA fails before anything was
  executed (first call after a program restart, `0x80040201`).
- `invoke` that first changes the content and then closes the window reports `window_closed` (short second look),
  not `changed`.
- UIA COM errors that escape a tool are reported with their code (`element_gone`, `uia_timeout`, `uia_error`) and
  message instead of a bare `error`.

### Changed (installation, client)
- `install/deploy.sh`: when the base folder check fails, the output now lists concrete next steps (ACL backup with
  `icacls /save`, the admin-only `icacls` commands from `CUSTOMIZING.md`, or another folder via `KRAFT_BASEDIR`);
  nothing is changed automatically.

### Fixed
- `install/install.ps1` creates `<root>\config.d` if it is missing (admin-only ACL inherited from the root); existing
  profiles are not touched.
- `vps/kraft-call.py`: `screenshot` without `format` takes it from the `--out` extension (`.png` -> png, `.jpg`/`.jpeg`
  -> jpeg); before, JPEG bytes ended up in a `.png` file. A contradicting `format` is kept with a warning on stderr.

## 0.5.0 (2026-11-09)

Gaps found in real use (Edge certificate warning page, elevated MSI wizard, "Map Network Drive").

### Added
- `act` action `type`: keystrokes (`WM_CHAR`) into one Win32 edit field or editable combo box in the background, optional
  `clear`. Refused for web content (Chromium activates its window on every focus change).
- `act` results for `set_value`/`type`: `reacted` (did anything else in the window change, values excluded) and, for
  every action, `foreground_changed` when the program activated a window itself.
- `windows {"process": ...}` and window selectors with `process` report hidden windows of that process (`hidden_matches`,
  process name and count only, not for title filters); `not_allowed` errors carry the process and how to allow it.
- Example profile `examples/config.d/60-installer.json` (msiexec and common setup process names).
- Live test `tests/live/web_installer_dialog.py` (Edge warning page, elevated test MSI, "Map Network Drive") and unit
  tests for the text input helpers.

### Changed
- `set_value` on Win32 edit fields and editable combo boxes: all but the last character via `WM_SETTEXT`, the last one
  as `WM_CHAR`, so dialogs react as to typing (plain `WM_SETTEXT` left "Finish" disabled, also with `CBN_EDITCHANGE`).
  `notify:false` restores plain `WM_SETTEXT`. If the dialog does not react, `effect` is `unchanged` with `value_set: true`
  (before: `changed`); setting the value a field already has reports `already`.
- Chromium windows: web content is woken and waited for once per page window (at most 3 s) and searched before the
  browser UI; `read` of a truncated browser window suggests `within:{role:"Document",index:0}`.
- `set_toggle` accepts `state` as boolean.
- `find`/`act` without `target` but with selector fields at the top level explain where the fields belong.

### Fixed
- The `act` result no longer shows the old value of a field that is now empty.

# Tools and application notes

## MCP tools

`tools/list` keeps the descriptions short (about 11.7 KB for all 13 tools, defaults and limits as JSON Schema
`default`/`maximum`), because MCP clients send it to the model with every request. This page is the full reference.

| Tool | Purpose |
|---|---|
| `windows` | Visible top-level windows of allowed programs (with popup menus, `hung`, DPI). With `process` it also says whether that process has windows outside the allowlist (`hidden_matches`). |
| `read` | Bounded tree read (elements, children per node, depth, time) with short IDs like `e12`. `compact: true` omits empty layout containers (`Pane`, `Group`, `Image`, `TitleBar`, ...) and flattens depth while keeping interactive controls, values and non-empty `Text`. Win32 combo boxes show their entries natively and complete (`items=`). Every read returns a `snapshot` ID (`s12`); `since` reads only the changes (see below). `native:true` lists the Win32 child windows without UIA (for windows whose UIA hangs); while an earlier `invoke` is still inside the program (its click opened a modal dialog), `read` gives this view by itself (`pending_call`), and also when UIA delivers nothing but the window before the time is up (`uia_incomplete`, `truncated: "time"`; `busy` when the program answers no messages either: captions only). |
| `find` | Find elements by selector `{name, name_contains, aid, role, class, index, within}` or ID (`"e12"`, `{"id": "e12"}`); `rects:true` adds rectangles, input fields get `label` when the caption left of them differs from the UIA name, non-interactive hits inside a clickable/selectable control get `invokable_ancestor` (flat, with ID), and empty results report `minimized: true` on minimized windows or diagnostic `aid_matches` / `closest` hints for `name`/`name_contains` selectors without `aid` (without changing `count: 0`). |
| `act` | `invoke`, `click`, `toggle`, `set_toggle`, `expand`, `collapse`, `select`, `set_value`, `type`, `focus`, `scroll_into_view`, `nudge` (a harmless input event so WPF re-evaluates `CanExecute`, e.g. of a Next button); reports `effect` (`changed`, `window_opened`, `window_closed`, `unchanged`, `already`, `value_set`, `unverifiable`, `clipboard_changed` when only the clipboard changed, `dialog_opened` with `dialog.buttons` when a dialog appeared inside web content), for `set_value`/`type` also `reacted` (did anything outside the field react, e.g. a button got enabled; in Win32 dialogs no reaction means `effect: value_set`) and `foreground_changed` if a program activated itself. `set_value` on a Win32 drop-down list chooses the entry like a user selection (`CB_SETCURSEL` + `CBN_SELCHANGE` + `CBN_SELENDOK`, exact text only), on an editable combo box text equal to an entry chooses it (`in_list`), on a date/time picker it sets the date/time (`yyyy-MM-dd` or `dd.MM.yyyy`, optionally with `HH:mm[:ss]`, or only `HH:mm[:ss]`) and the program is notified (`notified: false` and `effect: unverifiable` if the control does not notify), on a `RangeValuePattern` control (slider, spinner, numeric up/down without a writable `ValuePattern`) it parses an invariant-culture number (`'.'` decimal separator), checks `[min, max]`, and calls `RangeValue.SetValue`, and read-only edit/value/range fields return `read_only`; `select` with `value` on a Win32 combo box chooses that entry like `set_value`; `click` posts mouse messages (`WM_LBUTTONDOWN`/`UP`) to the window under the element's centre, without moving the mouse or changing the foreground, for buttons that ignore `invoke` (`effect: unchanged`; MFC buttons, custom-drawn installers with control ID 0); a name selector that also matches a title bar button (e.g. `Close`) takes the single match outside the title bar, otherwise `ambiguous_target` lists the candidates with `aid`; `select` on a list view row works like an arrow key and returns `list.selected`, on a tab it notifies the dialog, with `within` on a list box it searches all rows natively. `type` on a console window (`CASCADIA_HOSTING_WINDOW_CLASS` of Windows Terminal or `ConsoleWindowClass`) without `target` writes the text into the console input buffer of the program running in it (`WriteConsoleInput`, `\n` is Enter): result `effect: typed_console` with `pid`, `process`, `chars` and `console_tail` (last 15 non-empty lines of the visible screen after 300 ms, left out with `secret`); in Windows Terminal the candidates are all console programs of the session that have no classic console window of their own, not only those in the tabs of this window: without `pid` a single allowed one is taken, otherwise `ambiguous` lists the candidate `pid`s; pass `pid` when several consoles are open and check `pid`/`process` in the result; the program must be on the allowlist (`not_allowed`), `console_attach_failed` for a program of another session or higher integrity level. A disabled target is retried until `timeout_ms` (max 120000); `invoke` that starts a program waits for its window (`late_window_ms`); `hidden_opened` names processes outside the allowlist whose windows appeared. Win32 and WinForms push buttons are clicked with `WM_COMMAND(BN_CLICKED)` to the parent, which returns at once even if the click opens a modal dialog; if a click stays inside the program anyway (`pending_call`), or UIA to a dialog times out, `invoke` on a dialog push button by `name`/`aid` (control ID) is done without UIA (`native: true`). `within` must be unique (`ambiguous_within`); `not_found` inside `within` names the scope and the list's selection, `active_tab` when the window has Win32 tabs (plus `minimized: true` and a hint when the window is minimized), and for `name`/`name_contains` selectors without `aid` may attach `aid_matches` (exact `aid` match) and `closest` (up to 2 token-similar controls of the same role). A window disabled by a message box or dialog of the program gives `blocked` with `blocking_windows`; a program that does not respond is waited for up to `timeout_ms` (`waited_hung_ms`) before `app_hung`. |
| `menu` | Whole menu path in one call, menu bar or context menu. When a native menu closes but its owner remains busy, verification waits up to 12 seconds for a delayed dialog unless you specify `verify_ms`. `effect: "changed"` as soon as the content of the window differs (an open menu itself does not count); without a visible change kraft watches 1.5 s for a late dialog and then says `menu_closed` or `unchanged`. With an explicit `verify_ms` a change does not end the wait: use it when a dialog follows the first change. Only a menu name lists its entries (`menu_opened`); a command that starts another program reports its window (`window_opened`) or `process_started`; an open message box gives `blocked` with `blocking_windows`. Win32 menu bars open natively like Alt+letter or Alt+arrow keys; a path ending at a submenu lists its entries; context menus fall back to a right click on the element in the background. If only the system menu of the window opens (Restore, Move, Close), it is closed again and the error `menu_not_opened` carries `system_menu: true`. |
| `wait` | Wait on the machine (adaptive polling) until a window or element appears, disappears or matches `enabled`, or until any condition in `any` holds (`element`, `window_opened`, `window_closed`, `changed`). Fails immediately on `ambiguous_within`, `bad_args`, or `not_allowed` instead of polling until timeout. One call waits at most 60 s. Optional `after_read` returns the resulting window tree/diff in the same call. |
| `verify` | Check a list of conditions in one call without operating anything (see below). |
| `batch` | Execute 1 to 50 core steps (`act`, `wait`, `verify`, `menu`, `read`, `find`, `close`, `launch`, `kill`, `windows`) in ONE call on the machine with a shared default `window`, `window: "opened"`, `fast: true`, `follow_window: true`, and optional `after_read` (see below). |
| `close`, `launch`, `kill` | Close windows (a Yes/No box without Cancel gives `close_refused` with its `buttons`); start programs listed in the config (in the program's own folder; a program that hands its window to another process (Store apps, Settings, File Explorer, a running browser) returns that new window marked `handed_off`; `reuse_existing: true` returns a single already-open allowed window of the same executable with `reused: true` without spawning, matching executable only and optional `wait_title`; without `reuse_existing`, an early exit with an existing window of the same executable stops after a 2 s grace period and returns `window: null` with `existing_window`/`existing_windows`); kill only processes it started. |
| `record` | Action recorder. `start` (`label`, `images` both/after/none, `show_text`, `max_steps`): from then on every `act`, `menu`, `close`, `launch` and `kill` becomes a step with an image of the window before (target element framed and numbered) and after, every `verify` a step with the after image only (the checked state), a caption ("Invoke Button \"Next >\""), effect, timing and errors; changing Cua Driver calls are listed without images. `stop` returns the folder with `index.html` (report), `steps.md` (Markdown with the after images) and `steps.json`. `status`, `list`. The report is rewritten after every step and a recording continues after an agent restart. Fetch it to the controller with `kraft-call.py <host> record-fetch <session\|latest\|current> [<dir>]` (`current`: the running recording). |
| `screenshot` | Window or desktop image, fully rendered and DPI-correct. `auto` takes a screen crop when the window is unobstructed, otherwise `PrintWindow(PW_RENDERFULLCONTENT)`, repeating a blank capture until two agree (`stable: true` always compares two). Result: image, `rect` (physical screen pixels), `scale`, `method`, `complete`; black window-border lines are trimmed (`border_trimmed` [l,t,r,b]). Screen point = `rect[0..1]` + image point / `scale`. `restore` captures a minimized window without activating it. Behind a lock screen or a UAC prompt, and in a disconnected session, `auto` uses `PrintWindow` and says why (`method_fallback_reason`); `method: "screen"` and `desktop: true` fail with `screen_unavailable`. |

## Virtualized lists: `read` with `collect`

Web pages often render only the visible rows of a long list. `collect` names the role of the rows, `within` the list:

```
read    {"window":..., "within":{"role":"List","name":"Entries"}, "collect":"ListItem", "timeout_ms":60000}
        -> "count":312, "rows":["...", ...], "gaps":0, "rounds":24
```

It scrolls to the first row, then down to the last one, and joins the rows by their overlap (`timeout_ms` default 30000, max 60000;
`truncated:"time"` if that was not enough). `gaps` > 0: between two steps no row was seen twice, rows may be missing. The scroll
position changes; rows have no IDs, operate one with `act scroll_into_view`/`invoke` after a normal `read`.

## Diff reads: `read` with `since`

After an action, read only what changed instead of the whole window again:

```
read    {"window":{"title_contains":"Settings"}}                    -> tree, "snapshot":"s3"
act     {"window":..., "target":"e12", "action":"invoke"}
read    {"window":..., "since":"latest"}                            -> only the changes
```

`since` is a snapshot ID of an earlier read of the same window (`"s3"`) or `"latest"` (the newest snapshot of this window
with the same `within`, `offset`, `view`, `max_elements`, `max_children`, `max_depth` and `rects`). The result has no `tree`,
but `diff` (lines `+` new, `~` changed, `-` removed with the old line and ID, or `no change since s3`), `changes`
`{added, changed, removed}`, `since` and the new `snapshot`. With `format:"json"`, `list` holds only the new and changed
nodes (`change`: `added`/`changed`) and `removed` the IDs that expired.

- IDs: elements that are unchanged or only changed keep their ID (it now points at the new element), new elements get new
  IDs, IDs of removed elements become invalid. A full read without `since` keeps
  the ID of elements that are still there with the same RuntimeId, role, name and automation ID; all other IDs of the window expire.
- Identity of an element: its UIA RuntimeId, otherwise its path (parent, role, name, index among siblings with the same
  role and name). What is compared is the element's output block without its ID (line, native combo entries and list rows).
- Up to 8 snapshots per window and 200 in total are kept in memory; an unknown, expired or non-matching snapshot gives a
  normal full read with a `hint` saying why. A read that was truncated (`truncated`) can show cut-off elements as added or
  removed.

## `verify`

Several conditions in one call; nothing is operated. `ok:false` is a normal result, not an error.

```
verify  {"window":{"title_contains":"Settings"}, "wait_ms":5000, "checks":[
          {"element":{"role":"Edit","aid":"name"}, "value":"Alice"},
          {"element":{"name":"Save"}, "enabled":true},
          {"element":{"name":"Dark mode"}, "toggle":"on"},
          {"element":{"name":"Busy"}, "exists":false},
          {"window_closed":{"title_contains":"Progress"}}]}
```

Conditions (exactly one per check): `exists`, `enabled`, `selected`, `focused` (true/false), `value`, `value_contains`,
`name` (names compare like selectors: without `&`, `...` and case), `toggle` (`on`/`off`/`mixed`), `window_open` /
`window_closed` (`{hwnd|title|title_contains|process|class|pid}`, top-level windows of allowed programs). `element` is a target as in
`act` (ID or selector). `wait_ms` (default 0, max 30000) checks again every 250 ms until all hold. The result has `ok`,
`failed` and per check `index`, `ok`, `actual`, `expected` and `reason` (`not_found`, `mismatch`, `no_value`,
`ambiguous_target`, `search_truncated`, `still_present`, `no_window`, `still_open`, ...). `value` and `value_contains` on password
fields (or fields a secret was written into) are refused with `secret_field`: neither the value nor a match result is
given. `actual` values are cut at 200 characters.

`kraft-call.py`: a `verify` with `ok:false` ends a `batch` like an error (the step carries `"verify_failed":true`) and
gives exit code 1 for a single call.

```
kraft-call.py pc1 batch '[{"tool":"act","args":{...}},
                          {"tool":"verify","args":{"window":{...},"wait_ms":3000,"checks":[{"element":{"name":"Done"},"exists":true}]}}]'
```

## Fast multi-step workflows: `batch`, `after_read`, `verify`, `compact`, `wait.any`

To avoid extra LLM roundtrips and screenshot loops on wizards and forms:

- **`batch` (server-side):** run all steps of a form or wizard page in one RPC call on the machine. `window` at the top level is inherited by steps that omit their own; a step may pass `"window": "opened"` to act on a dialog opened by an earlier step; `follow_window: true` (default) follows a wizard that replaces its HWND (`replaced_by`). `fast: true` automatically sets `verify: "fast"` on intermediate `act` steps (before the last `act`), while keeping full verification on the final action. Active `record` sessions still record every step individually with before/after images. On error or failed `verify`, `batch` stops (`stop_on_error: true`, default) and returns all results so far plus `after` (when `after_read` is set).

```
batch  {"window":{"process":"msiexec.exe"}, "fast":true, "after_read":"auto", "compact":true, "steps":[
         {"tool":"act", "args":{"target":{"role":"CheckBox","name_contains":"accept"}, "action":"set_toggle", "state":"on"}},
         {"tool":"act", "args":{"target":{"role":"Button","name":"Next >"}, "action":"invoke"}}]}
```

- **`after_read` (`"auto"` | `"diff"` | `"tree"` | `"compact"`):** supported on `act`, `menu`, `launch`, `wait` and `batch`. Attaches the post-action read (`after`, with fresh IDs) directly to the response — targeting a newly opened window if `opened` is non-empty, or attaching `windows_after` when the window closed. In `"auto"` mode, small updates return a diff (`since: "latest"`), while major page turns (>= 60 % new/changed nodes, e.g. wizard Next) or windows without an earlier snapshot return the full tree automatically.
- **`act` `verify` (`"full"` | `"fast"` | `"none"`):** `"fast"` skips the post-change close-grace pause and outside-field `reacted` polling on `set_value`/`type` (ideal for filling multiple fields before clicking Next/OK; `"full"` looks for a reaction until the program has been silent for 400 ms, at most 800 ms, and with `quiet_ms: 0` always 800 ms); `"none"` sends the action and returns immediately (`effect: "sent"`, `verified: false`). Both `"full"` and `"fast"` end as `effect: "unchanged"` with `quiet_exit: true` once the program has been silent (no WinEvent of its process or of any top-level window, last check unchanged, window responsive): `"full"` after 1000 ms, an explicitly chosen `"fast"` after 250 ms (the `fast` that `batch` `fast: true` implies keeps 1000 ms). `quiet_ms` changes the limit per call (values below 100 ms count as 100); `quiet_ms: 0` waits the whole `verify_ms`: use it, or a `wait` step, when the effect follows a silent pause such as an answer from a server. There is no quiet exit with `fallback: "auto"`, for windows with child windows of another process, or without event hooks. `true`/`false` are accepted as `"full"`/`"none"`; `batch` takes the same values in its `verify` option for all `act` steps without their own.
- **`act` `verify: "events"`:** the cheapest check that still looks at the program. kraft reads nothing from the window; it listens to the program's own accessibility events from just before the action: `effect: "reacted"` once a burst has settled (40 ms without a new event), `effect: "silent"` after 250 ms without any (only if the window answers). `events` is the count, `verified` stays `false`: an event shows that the program answered, not what changed, and a program that redraws on its own (clock, progress) always "reacts". Opened and closed windows are still reported, and toggle, expand/collapse, select and set_value still report `changed`/`unchanged` from the state they can read. Default budget 1000 ms (`verify_ms`). Falls back to `"fast"` with a `verify_note` when no event hook is available or another process draws the content (UWP, WebView2); `events` itself never triggers `fallback: "auto"` (the `fast` it falls back to does). A plain click often "reacts" through focus or the pressed state alone, and events that a previous step left behind count too; a child process started by the action is still waited for; if the budget ends while the program does not answer, the result is `unchanged` with `busy: true` and a hint. Use it for runs of deliberate clicks and confirm the outcome once at the end with `verify`, `wait` or `after_read`.
- **Repeated selectors in a `batch`:** a selector search walks the whole window to make sure the match is unique, which is most of the time of a step on slow providers. A step with the same selector and window as an earlier step reuses that element while every step in between found that nothing happened (`unchanged`, `already`, `silent`, or a reading tool) and the element still matches, has a rectangle and its native window, if it or a near ancestor has one, is visible (a control on a hidden wizard or tab page is searched again). A step that ended with `busy: true` also makes the next step search again. After any other outcome, including `sent` and `reacted` where kraft did not look, the next step searches again, so a selector that became ambiguous is still reported. Selectors with `index`, `within` or `ref` and list rows are always searched again; `reuse_targets: false` switches the reuse off. IDs from `read`/`find` skip the search altogether and are the fast way to address elements in a run of steps.
- **`read` `cells` (default `false`):** a Win32 list view lists its rows natively, one line per row: `Row 2 e18 (selected): Alarm 003 | 10:15 | open` (up to 500 rows, more with a larger `max_children`, and 32 columns; what does not fit into `timeout_ms` is counted in `[+N more, offset]` with `truncated: "time"`). A row without an ID was not shown by UI Automation: target it with `{role: ListItem, name}`. `cells: true` reads the cells as elements of their own (slow: one proxy call per cell).
- **`screenshot` `stable` (default `false`):** with `PrintWindow`, the first capture with content is returned; only a blank (one-colour) capture is repeated until two agree. `stable: true` always captures until two consecutive images are identical (window still painting).
- **`read` `compact: true`:** strips empty layout containers (`Pane`, `Group`, `Image`, `TitleBar`, ...) and flattens indentation depth while keeping interactive controls, values, layout labels and non-empty `Text`.
- **`wait` with `any` and `enabled`:** wait locally until ANY of 1 to 20 conditions holds (`{element, gone?, enabled?}`, `{window_opened: true|{process,title,title_contains,class,pid}}`, `{window_closed: true}`, `{changed: true}`) and optionally return `after_read` right away — no polling loops needed. `window_opened` with a filter also reports a window that was open before and has a matching title only now (`title_changed: true`: installers keep their window and change its title). A window that matched from the start does not count; `wait_timeout` then lists it under `already_open`.
- **`window_not_found`:** if the title asked for has changed, `closest_windows` lists the open allowed windows with a similar title.
- **Argument types:** whole numbers and truth values are also accepted as text (`"300"`, `"true"`), and a number counts as text in selectors (`{"aid": 1157}`). Anything else gives `bad_args` with the name of the argument, and so does an unknown field in an element or window selector (`{"role": "Button", "text": "Cancel"}`). An object copied from a result works as it is: its `id` or `hwnd` counts, the other fields are ignored.
- **Window objects** in results carry `owner`, `menu`, `minimized`, `hung`, `foreground` and `foreign` only when they apply.
- **`screen_locked: true`** in a result or error of kraft's own tools (not of passed-through ones, and not after `busy` or `timeout`): the agent's session is locked. Reading and operating windows keeps working behind the lock screen; a caller that must not do that has to stop here.

```
wait   {"window":{"process":"msiexec.exe"}, "timeout_ms":60000, "after_read":"compact", "any":[
         {"element":{"role":"Button","name":"Finish"}, "enabled":true},
         {"window_opened":true},
         {"window_closed":true}]}
```

## Visual fallback and pointer/keyboard input

When a window exposes no readable UI Automation controls (canvas, owner-drawn UI, occluded web view, or custom framework),
kraft can fall back to visual inspection and coordinate/keyboard input inside the same MCP interface, while still enforcing
the allowlist, window bounds, occlusion checks, and effect verification:

- **`read` with `visual: "auto"` | `"always"`:** detects windows with zero readable client controls (ignoring window chrome
  such as title bar buttons and scroll bars) and attaches a JPEG screenshot (`visual_fallback: true`, `visual_reason`,
  `screenshot: {capture_id, width, height, rect, scale, method, complete}`) in the same call.
- **Coordinate mapping (`capture_id`):** every window screenshot returns a `capture_id` (`c1`, `c2`, ...). Passing
  `capture_id` with `x`/`y` (and `to_x`/`to_y` for `drag`) converts image coordinates back to exact physical screen
  pixels inside the target window, compensating for `max_dim` downscaling, border trimming, region crops, and window moves.
  Without `capture_id`, `coords: "window"` (default) interprets `x`/`y` relative to the window frame (divided by optional
  `scale`), and `coords: "screen"` validates that the physical point lies inside the allowed target window.
- **UIA-first fallback in one call:** passing both `target` and `x`/`y` (with `capture_id`) to `act` tries the UIA selector
  first and switches to the visual point in the same call if UIA returns `not_found` or `uia_timeout`
  (`method_fallback: "visual_point"`).
- **Pointer and keyboard `act` actions:** `click`, `double_click`, `right_click`, `drag`, `scroll` (`delta`, `horizontal`),
  `move`, `key` (`keys: "ctrl+s"` | `"return"` | `["ctrl", "shift", "p"]`), and Unicode `type` without `target`.
  Every action verifies its effect via pixel diff (`visual_change: {pixels, percent, region}`), window open/close, and
  WinEvents. `delivery` (`auto` | `background` | `foreground`) tries background messages on classic Win32 windows and uses
  foreground `SendInput` (with `WindowFromPoint` occlusion verification) where needed; `respect_user_ms` aborts foreground
  input when the user recently moved the mouse or typed (`user_active`), and `restore_focus: true` restores the previous
  foreground window and cursor afterwards.
- **`after_read` visual modes:** `after_read: "visual"` always attaches a fresh window screenshot; `after_read: "auto_visual"`
  (or `after_read: "auto"` with `visual: "auto"`) returns a UIA diff/tree when the window is readable and a screenshot when
  it is not. Works on `act`, `menu`, `wait`, `launch`, and `batch`.

## Passthrough to Cua Driver

Off by default. With `"passthrough": true` in `config.json`, any other tool name is forwarded unchanged to Cua Driver
if it runs in the same session. A deny list blocks risky forwarded tools by default (process start/kill, clipboard,
driver config, installers). Forwarded tools are **not** limited by the kraft allowlist and their images do not pass
kraft's image filters; deny more tools in `config.json` if that matters for you (see [`CUSTOMIZING.md`](../CUSTOMIZING.md)).

## Notes on applications

- **Web content in Edge/Chrome** (`Chrome_WidgetWin_1`): Chromium builds the UIA tree of a page only after the first
  UI Automation access and fills it asynchronously. kraft wakes the renderer, waits once per page window (at most 3 s)
  and searches the page before the browser UI. Web fields: `set_value` (background). `type` and `focus` are not
  possible in the background there: every focus change activates the browser window (`foreground_changed`).
  Cua Driver 0.75.4 and later types into a background Chrome as real key codes and 0.74.2 and later scrolls Chromium and
  Electron windows in the background: use its `type_text` and `scroll` through passthrough for those cases instead of
  kraft `type`/`focus` (check the installed version with `cua-driver --version`).
- **Win32 dialogs**: `set_value` on edit fields and editable combo boxes sends all but the last character via
  `WM_SETTEXT` and the last one as `WM_CHAR`, so dialogs react like to typing (e.g. "Map Network Drive" enables
  "Finish"). `notify:false` restores plain `WM_SETTEXT`. `type` sends every character as `WM_CHAR` to the one field
  (autocomplete may interfere; the result is verified).
- **Installers**: the agent runs elevated, so elevated setup wizards work once their process is allowed, e.g. with
  [`examples/config.d/60-installer.json`](../examples/config.d/60-installer.json).
- Live tests for these cases: [`tests/live/README.md`](../tests/live/README.md).

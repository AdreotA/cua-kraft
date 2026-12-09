# cua-kraft

**An MCP server that lets AI agents operate Windows desktop programs through UI Automation instead of screenshots and
mouse clicks, and checks the effect of every action.**

![An MCP client exports a certificate through the Certificate Export Wizard via cua-kraft; every step verified](docs/demo.gif)

<sub>MCP tool calls (left) and the window kraft sees after each call (right), recorded in a Windows 11 VM; pauses between steps shortened.</sub>

> **Unofficial.** cua-kraft is an independent tool that works with Cua Driver. It is not made by, affiliated with or
> endorsed by Cua AI, Inc. "Cua" and "Cua Driver" are trademarks of Cua AI, Inc.

A small Windows agent that lets AI agents and scripts operate desktop applications through **UI Automation instead of
pixels**: read a window in one bounded pass, act on controls without moving the mouse or stealing focus, verify every
action, and keep secrets out of results and logs. It can run next to [Cua Driver](https://github.com/trycua/cua) and
forward unknown tools to it, so callers need a single endpoint.

## Why not screenshots?

Screenshot-based computer use looks at pixels and clicks coordinates, and needs an image (and a vision model) for every
step. kraft reads the window's UI Automation tree, addresses controls by name or ID and acts in the background (no
mouse, no focus change), then reports what changed (`window_opened`, `changed`, `unchanged`, ...). Screenshots stay
available (`screenshot`) and still win where no accessibility tree exists (games, canvas UIs).

We have not benchmarked kraft against a vision-model agent. What we did measure (2026-12-03, kraft 0.6.7 and 0.6.8
against Cua Driver 0.73.0, in a Windows 11 VM: Hyper-V, 4 vCPU, 8 GB, 1024x768 at 100 %, English UI; both as local stdio MCP
servers, kraft through the SSH bridge from the quick start, Cua Driver through `cua-driver mcp` to its daemon; one
script per tool and task, written against each tool's own tools, the result checked outside the tool). Neither tool
wins everywhere.

**Microsoft Management Console snap-ins** (what kraft was built for; wall time per run including program start, Cua
Driver reading its accessibility tree with screenshots off, the Application log filled to 24 400 entries; kraft 0.6.8
gave the same results in a recheck of the certificates, wizard and context menu tasks):

| Task | Cua Driver 0.73.0 (tree, no screenshots) | kraft 0.6.7 |
|---|---|---|
| Event Viewer, System log: read the first 10 events | 5 of 5, median 9.7 s | 5 of 5, median 5.2 s |
| Event Viewer, Application log (24 400 rows): first 10 events | 0 of 3: reads ran into the 5 s limit without the list, then Event Viewer crashed (every run) | 3 of 3, median 5.3 s |
| Certificates snap-in: open "Personal → Certificates", read the list | 5 of 5, median 14.3 s | 5 of 5, median 0.9 s |
| Read the Application log 20 times in a row | 0 of 20: the first four reads ran into the 5 s limit without the list, then Event Viewer crashed | 20 of 20 (and 60 of 60), no crash |
| Certificate export wizard to its last page, then Cancel | 5 of 5, median 5.8 s for the steps | 5 of 5, median 4.4 s for the steps |
| Win32 context menu: All Tasks → Export... on a certificate | right-click sent, menu entries not addressable; `invoke_menu` does not find the MMC menu bar | 3 of 3, 0.7 s (`menu` with the whole path) |

Cua Driver reads ran with `timeout_ms` 5000, as in our earlier measurement; 13 of its 14 s in the certificates task are
three tree reads of 4 to 5 s each. The wizard was opened the same way for both (kraft's context menu) and only its steps
were timed, without pauses.

**Everyday Windows 11 apps** (5 runs per tool and task, all succeeded; median time from the open window to the
checked result, program start listed separately below):

| Task | Cua Driver 0.73.0 | kraft 0.6.8 |
|---|---|---|
| Calculator: 12 × 34 =, read the display | 2.5 s | 5.5 s (each button press waits about 0.9 s for its check) |
| Notepad: type a line, File → Save as, file name, Save | 3.7 s | 2.8 s |
| Settings: System → About, read the Windows edition | 2.3 s | 2.6 s |
| File Explorer: rename a file (value of the Name cell) | 0.2 s | 3.6 s |
| Edge, web form: name, drop-down, checkbox, submit, read the result | 2.9 s (tree); 31.8 s with Cua's browser tools, about 6 s per action | 3.0 s |
| Task Manager, Details: filter for Notepad, read its PID | 4.9 s (one read of the filtered list took 3 s) | 1.2 s |
| Edge, canvas without accessibility tree: find the red square in a screenshot, click it | 0.6 s | no click by coordinates of its own; Cua Driver's `get_window_state` and `click` forwarded through kraft: 0.4 s |
| Program start (the window above, until it is reported) | 0.6 to 1.3 s, Edge and Settings 4 to 5 s | 0.4 to 1.1 s |

What each tool needed on the way (kraft 0.6.7 is the version measured first; 0.6.8 fixes its gaps):
- kraft 0.6.7 `launch` did not see the window when the program hands it to another process (Notepad and Calculator
  from the Store, Settings, File Explorer, Edge): it waited until its time limit (default 30 s) and returned without a
  window. 0.6.8 takes the single new window of an allowed process and marks it `handed_off`.
- kraft 0.6.7 `menu` did not open WinUI menus (Notepad's menu bar, the Windows 11 context menu in File Explorer), and
  `act toggle` on a web checkbox reported `unchanged`; both work in 0.6.8 (`menu` with the whole path, `set_toggle`).
- Cua Driver did not select the drop-down entry with a background click or `set_value`; a `foreground` click did (it
  brings Edge to the front for a moment). Its browser tools need the daemon started with `--grant existing-profile`.
- kraft checks the effect of every action and reports it (`changed`, `window_opened`, ...); Cua Driver mostly answers
  "sent, effect not verified". That check is most of kraft's extra time: about 0.8 s per Calculator button and 3 s in
  File Explorer, where the Name cell does not read back the new name (0.6.7 reported `unchanged` there although the
  file had been renamed; 0.6.8 reports `changed` with a `value_check` note).

**Web sites and more desktop programs** (kraft 0.6.8, 3 runs per tool and task; median wall time per successful run
including the program start, which took kraft 0.4 to 1 s and Cua Driver about 5 s for Edge and 0.5 s for FileZilla):

| Task | Cua Driver 0.73.0 | kraft 0.6.8 |
|---|---|---|
| Google: search, read the result links, open the first one | 3 of 3, 7.9 s | 3 of 3, 4.2 s |
| YouTube: search, read the video titles | 0 of 3: the search was not submitted (background and foreground click on Search, Enter in the field, typing the query) | 3 of 3, 4.8 s |
| Wikipedia: search, open the article from the results, read a sentence | 3 of 3, 8.8 s | 3 of 3, 5.7 s |
| X: open a profile, read the newest posts | 3 of 3, 5.6 s | 3 of 3, 2.3 s |
| GitHub: download a release asset (checked: file content) | 3 of 3, 11.5 s (scroll and click only in the foreground) | 3 of 3, 2.2 s |
| Reddit: read the post titles of a subreddit | blocked: "Prove your humanity" page | blocked: same page |
| FileZilla 3.72.1, Site Manager: new SFTP site with host and user, OK (checked in `sitemanager.xml`) | 3 of 3, 10.9 s (the Win32 menu is not reachable; Ctrl+S in the foreground) | 3 of 3, 6.4 s (`menu` with the whole path) |
| FileZilla, local pane: go to a folder, list its files | 3 of 3, 5.2 s (Enter only in the foreground) | 3 of 3, 3.9 s |
| LibreOffice 26.8 Writer and Calc: read a paragraph, read a cell | not possible: the text is not in the accessibility tree (paragraphs are unnamed elements, cells are not exposed) | not possible: same; a screenshot would show it |

Notes:
- We did not solve the CAPTCHA on Reddit. Microsoft Word, Excel and Outlook were not tested (no license in the VM).
- GitHub loads the asset list only when it scrolls into view: kraft did that with `act scroll_into_view` on the
  "Assets" button; Cua Driver's `scroll` and its click on the link worked only with `delivery_mode: foreground`.
- Every Cua Driver foreground action brings the window to the front for a moment; kraft did all of these tasks in the
  background.
- kraft's 6.4 s in the Site Manager are mostly four field actions of about 1.2 s each (search plus effect check).
- Writing into LibreOffice did not work for kraft (no writable value, VCL menus not opened); Cua Driver's `type_text`
  answered "sent, not verified" and we could not read the result back with either tool.

One VM, our own tasks, one script per tool; another agent may find faster paths in either tool. Any Cua Driver tool
that kraft does not have is forwarded to Cua Driver if it runs in the same session (see Tools), so with both installed
an agent can use either. The earlier measurement (2026-10-28, kraft 0.1.0 against Cua Driver 0.34.0 on a laptop) is in
the history of this file.

## How it works

```
MCP client (Claude Desktop, ...)                  Windows (user session, elevated)
  ssh admin@127.0.0.1 ─────┐
Linux controller           ├──► kraft.exe bridge ──named pipe──► kraftw.exe serve ── UIA3 / Win32 ──► applications
  kraft-call.py / ssh ─────┘   (stdio ⇄ pipe, starts           (MCP server, allowlist,
                                 the agent on demand)            time limits, redacted log)
```

- **Agent** (`agent/`, C#/.NET 8, self-contained win-x64): `kraftw.exe serve` runs in the interactive user session,
  started on demand by a scheduled task and ended after an idle period. It speaks MCP (JSON-RPC, one message per line)
  on the named pipe `\\.\pipe\<instance>`, which only the same user at high integrity can open. No network port.
- **Bridge**: `kraft.exe bridge` connects stdio to the pipe and verifies that the pipe server is the elevated agent
  from its own folder. It runs inside an SSH logon of an administrator (elevated), from the same machine or another.
- **Controller** (`vps/`, Python 3, standard library only): `kraft-call.py` for shell use with a per-host session daemon,
  `kraft-remote.sh` as a stdio MCP server for MCP clients. Hosts come from `hosts.json` (see `examples/hosts.json`).

## Tools

| Tool | Purpose |
|---|---|
| `windows` | Visible top-level windows of allowed programs (with popup menus, `hung`, DPI). With `process` it also says whether that process has windows outside the allowlist (`hidden_matches`). |
| `read` | Bounded tree read (elements, children per node, depth, time) with short IDs like `e12`. Win32 combo boxes show their entries natively and complete (`items=`). `native:true` lists the Win32 child windows without UIA (for windows whose UIA hangs); while an earlier `invoke` is still inside the program (its click opened a modal dialog), `read` gives this view by itself (`pending_call`). |
| `find` | Find elements by selector `{name, name_contains, aid, role, class, index, within}`; `rects:true` adds rectangles, input fields get `label` when the caption left of them differs from the UIA name. |
| `act` | `invoke`, `toggle`, `set_toggle`, `expand`, `collapse`, `select`, `set_value`, `type`, `focus`, `scroll_into_view`, `nudge`; reports `effect` (`changed`, `window_opened`, `window_closed`, `unchanged`, `already`, `value_set`, `unverifiable`, `clipboard_changed` when only the clipboard changed, `dialog_opened` with `dialog.buttons` when a dialog appeared inside web content), for `set_value`/`type` also `reacted` (did anything outside the field react, e.g. a button got enabled; in Win32 dialogs no reaction means `effect: value_set`) and `foreground_changed` if a program activated itself. `set_value` on a Win32 drop-down list chooses the entry like the keyboard (`CB_SETCURSEL` + `CBN_SELCHANGE`, exact text only), on an editable combo box text equal to an entry chooses it (`in_list`), on a date/time picker it sets the date/time and the program is notified; `select` on a list view row works like an arrow key and returns `list.selected`, on a tab it notifies the dialog, with `within` on a list box it searches all rows natively. A disabled target is retried until `timeout_ms` (max 120000); `invoke` that starts a program waits for its window (`late_window_ms`); `hidden_opened` names processes outside the allowlist whose windows appeared. Win32 and WinForms push buttons are clicked with `WM_COMMAND(BN_CLICKED)` to the parent, which returns at once even if the click opens a modal dialog; if a click stays inside the program anyway (`pending_call`), or UIA to a dialog times out, `invoke` on a dialog push button by `name`/`aid` (control ID) is done without UIA (`native: true`). `within` must be unique (`ambiguous_within`); `not_found` inside `within` names the scope and the list's selection, and `active_tab` when the window has Win32 tabs. A window disabled by a message box or dialog of the program gives `blocked` with `blocking_windows`; a program that does not respond is waited for up to `timeout_ms` (`waited_hung_ms`) before `app_hung`. |
| `menu` | Whole menu path in one call, menu bar or context menu. Only a menu name lists its entries (`menu_opened`); a command that starts another program reports its window (`window_opened`) or `process_started`; an open message box gives `blocked` with `blocking_windows`. Win32 menu bars open natively by their mnemonic (like Alt+letter); a path ending at a submenu lists its entries; context menus fall back to a right click on the element in the background. |
| `wait` | Wait on the machine until a window or element appears or disappears. |
| `close`, `launch`, `kill` | Close windows (a Yes/No box without Cancel gives `close_refused` with its `buttons`); start programs listed in the config (in the program's own folder); kill only processes it started. |
| `screenshot` | Window or desktop image, fully rendered and DPI-correct (screen copy or `PrintWindow`). |

Any other tool name is forwarded unchanged to Cua Driver if it runs in the same session (`passthrough`). A deny list
blocks risky forwarded tools by default (process start/kill, clipboard, driver config, installers). Forwarded tools are
**not** limited by the kraft allowlist and their images do not pass kraft's image filters; set `"passthrough": false`
or deny the tools if that matters for you.

## Quick start (one Windows PC, no build machine)

Needs: Windows x64 (used on Windows 11 and Server 2022/2025), an MCP client that starts stdio servers, and an
administrator account that you work in: the agent runs on the installing account's own desktop, so a separate admin
account entered only at the UAC prompt does not work (the installer refuses it).

1. **Install.** Download `cua-kraft-<version>-win-x64.zip` from
   [Releases](https://github.com/AdreotA/cua-kraft/releases), check it against the SHA-256 in the release notes
   **before** extracting (`Get-FileHash .\cua-kraft-<version>-win-x64.zip`), extract it to a folder, and in an
   **elevated** PowerShell in that folder run:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install\install-local.ps1 -Zip <path>\cua-kraft-<version>-win-x64.zip -Sha256 <sha256>
   ```
   If `C:\Tools` already exists as a normal folder, the installer stops with "Base folder unsafe": pass
   `-BaseDir` with a folder that does not exist yet (e.g. `-BaseDir C:\KraftTools`).
   It installs to `C:\Tools\cua-kraft` (admin-only folder), registers the on-demand task `cua-kraft-agent` and creates
   `config.json`, which allows only `mmc.exe` (Event Viewer, Certificates, Services) until you add programs.
2. **Allow a local SSH logon that can only start the bridge** (once). The agent's pipe accepts only elevated callers;
   an SSH logon of an administrator is elevated, so the MCP client does not have to run as administrator. The key below
   is restricted to `kraft.exe bridge` (no shell, no forwarding) and sshd listens on 127.0.0.1 only. **But:** the key
   has no passphrase, so every program running under your account can use it and operate the allowlisted programs
   **elevated**. With the default list (MMC: Services, Event Viewer, Certificates) that amounts to administrator rights
   in practice. Use this on a single-user machine without untrusted software, keep the allowlist small, and remove
   `services` from `launch` in `config.json` if you do not need it. Elevated PowerShell (on a fresh Windows the first
   line downloads OpenSSH Server and can take 10 to 20 minutes):
   ```powershell
   Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
   Start-Service sshd; Set-Service sshd -StartupType Automatic      # first start writes sshd_config
   $cfg = 'C:\ProgramData\ssh\sshd_config'                          # ListenAddress must come before any Match block
   Set-Content $cfg (@('ListenAddress 127.0.0.1') + (Get-Content $cfg)); Restart-Service sshd
   New-Item -ItemType Directory -Force "$env:USERPROFILE\.ssh" | Out-Null   # missing on a fresh account
   ssh-keygen -t ed25519 -f "$env:USERPROFILE\.ssh\kraft_ed25519"   # Enter twice: no passphrase (BatchMode)
   $k = Get-Content "$env:USERPROFILE\.ssh\kraft_ed25519.pub"
   if ($k) { Add-Content C:\ProgramData\ssh\administrators_authorized_keys ('command="C:\Tools\cua-kraft\bin\kraft.exe bridge",no-pty,no-port-forwarding,no-agent-forwarding,no-X11-forwarding ' + $k) }
   icacls C:\ProgramData\ssh\administrators_authorized_keys /inheritance:r /grant "*S-1-5-32-544:F" "*S-1-5-18:F"
   ```
   If sshd was already in use on this machine, skip the `ListenAddress` line and decide yourself.
3. **Add it to your MCP client**, e.g. `claude_desktop_config.json` (the installer prints this with your user name):
   ```json
   {"mcpServers": {"kraft": {"command": "ssh", "args": ["-T", "-i", "C:\\Users\\<you>\\.ssh\\kraft_ed25519",
     "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new", "<you>@127.0.0.1"]}}}
   ```
   Restart the client and ask it to "launch certmgr and list my personal certificates".

   Tested on a fresh Windows 11 VM with this entry in Claude Desktop (asked the prompt above: it launched certmgr and
   listed the certificate, asking once per tool call), [MCP Inspector](https://github.com/modelcontextprotocol/inspector)
   (CLI, `--config`) and [mcpc](https://github.com/apify/mcpc).

**Uninstall:** elevated PowerShell: `Unregister-ScheduledTask cua-kraft-agent -Confirm:$false`, stop `kraftw.exe`,
delete `C:\Tools\cua-kraft`, remove the `kraft.exe bridge` line from
`C:\ProgramData\ssh\administrators_authorized_keys` and the key `~\.ssh\kraft_ed25519*`; remove OpenSSH Server if you
added it only for this (`Remove-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0`).

## Remote use from a Linux controller

1. **Build** on a Windows machine with the .NET 8 SDK, from the repository folder: `install/build.ps1 -Root .`, or from Linux with
   `KRAFT_BUILD_HOST=user@buildpc install/build-remote.sh` (uploads sources, builds, fetches `dist/cua-kraft-<version>.zip`).
2. **Install** on the target (admin account, OpenSSH server): `install/deploy.sh admin@target`. Installs to
   `C:\Tools\cua-kraft` (admin-only ACL), verifies package and installer by SHA-256 and registers the task
   `cua-kraft-agent`. A default `config.json` allows only `mmc.exe`. The base folder and all its parents must not be
   deletable or writable by non-admins (checked before every install; missing levels are created admin-only).
3. **Configure the controller**: copy `examples/hosts.json` to `vps/hosts.json` or `~/.config/cua-kraft/hosts.json`.
4. **Use**:
   ```
   vps/kraft-call.py pc1 list
   vps/kraft-call.py pc1 launch '{"name":"certmgr"}'
   vps/kraft-call.py pc1 read '{"window":{"title_contains":"certmgr"}}'
   vps/kraft-call.py pc1 act '{"window":HWND,"target":{"role":"TreeItem","name":"Personal"},"action":"expand"}'
   vps/kraft-call.py pc1 screenshot '{"window":HWND}' --out /tmp/w.png
   pass show test-account | vps/kraft-call.py pc1 act '{"window":HWND,"target":{"aid":"101"},"action":"set_value","secret":true}' --secret-stdin text
   ```

## Notes on applications

- **Web content in Edge/Chrome** (`Chrome_WidgetWin_1`): Chromium builds the UIA tree of a page only after the first
  UI Automation access and fills it asynchronously. kraft wakes the renderer, waits once per page window (at most 3 s)
  and searches the page before the browser UI. Web fields: `set_value` (background). `type` and `focus` are not
  possible in the background there: every focus change activates the browser window (`foreground_changed`).
- **Win32 dialogs**: `set_value` on edit fields and editable combo boxes sends all but the last character via
  `WM_SETTEXT` and the last one as `WM_CHAR`, so dialogs react like to typing (e.g. "Map Network Drive" enables
  "Finish"). `notify:false` restores plain `WM_SETTEXT`. `type` sends every character as `WM_CHAR` to the one field
  (autocomplete may interfere; the result is verified).
- **Installers**: the agent runs elevated, so elevated setup wizards work once their process is allowed, e.g. with
  [`examples/config.d/60-installer.json`](examples/config.d/60-installer.json).
- Live test for these cases: [`tests/live/`](tests/live/README.md).

## Security model

- kraft's own tools only read and operate windows of processes in `allow`; other windows appear only as a count, and
  when asked for a process by name (`process`) as process name and count (never title or content).
  Exception: `screenshot` with `desktop:true` shows the whole screen, including windows outside `allow`; it is on by
  default, switch it off with `"desktop_capture": false` in `config.json`. Forwarded Cua Driver tools are not
  restricted by `allow` either (see above).
- The program folder and its parents are admin-only (verified by `install/safe-base.ps1`), so a non-elevated process
  cannot swap the binaries that SSH logins and the elevated task start.
- Configuration lives in the program folder, writable only by administrators; it cannot be changed over MCP.
- Password field values never leave the agent; secrets are passed via stdin only and never logged.
- The scheduled task starts the agent through `start-agent.vbs`, which strips .NET runtime variables
  (`CORECLR_`, `COR_`, `COMPLUS_`, `DOTNET_`) that a non-elevated process could plant.
- The local quick start reaches the agent with a passphrase-less SSH key that is restricted to `kraft.exe bridge`:
  any program of that Windows account can use it and so operate the allowlisted programs elevated (with MMC
  snap-ins such as Services that is effectively administrator access). The remote setup keeps the key on the
  controller instead.
- Every call runs on its own worker thread with a deadline; hung UI providers lead to `timeout`, not a stuck agent.

## Customizing

Configuration, profiles (`config.d`), extensions (`agent/ext`) and controller settings: see
[`CUSTOMIZING.md`](CUSTOMIZING.md). Parallel feature work and pull requests:
[`docs/CONTRIBUTING.md`](docs/CONTRIBUTING.md). Pull requests from forks always fail the required privacy check (forks
get no secrets); a maintainer re-runs them from a branch of this repository.

## Requirements

Target: Windows x64 with OpenSSH server (used so far on Windows 11, Windows Server 2022 and 2025). Build (only when
not using a release package): a Windows machine with the .NET 8 SDK. Optional Linux controller: Python 3, OpenSSH
client and, for the session daemon, `systemd --user`.

## About

Written with substantial AI assistance (Claude) and tested on real Windows machines; issues and PRs welcome.

## License

MIT, see [`LICENSE`](LICENSE). Release packages also contain the .NET runtime and other third-party components, see
[`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt).

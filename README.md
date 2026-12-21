# cua-kraft

**Standalone, headless Windows UI Automation MCP server for real Windows apps (Win32, WinForms, MFC, MMC, installers)
where generic accessibility tools stall or steal focus.**

![Exporting a certificate through the Certificate Export Wizard via cua-kraft](docs/demo.gif)

## Quick start (no administrator rights)

1. Download `cua-kraft-<version>-win-x64.zip` from [Releases](https://github.com/AdreotA/cua-kraft/releases), check its
   SHA-256 (`Get-FileHash`), and extract it anywhere.
2. Add it to your MCP client (Claude Desktop, Claude Code, Cursor, ...) and list the programs it may operate:
   ```json
   {"mcpServers": {"kraft": {"command": "C:\\path\\to\\kraft.exe", "args": ["mcp", "--allow", "notepad.exe,mmc.exe"]}}}
   ```
3. Restart the client and ask: *"Open Notepad with kraft and type a line"* or *"launch certmgr.msc and list my
   personal certificates"*.

That is all: one self-contained `kraft.exe` (no .NET runtime, no Python, no service), running as your user.

## What it is for

- **Headless.** Acts through UI Automation patterns and Win32 messages: no mouse, no keyboard, no focus change. You
  can keep working while the agent operates a window in the background.
- **Classic Windows apps.** Win32 list views and combo boxes are read natively (thousands of rows in one call), MMC
  snap-ins, WinForms and MFC dialogs, wizard pages and installers work, menu paths and context menus run in one call,
  and a button that opens a modal dialog does not block the server.
- **Verified effects.** Every action reports what happened (`changed`, `window_opened`, `dialog_opened`, `unchanged`,
  `blocked`, ...), so the agent does not need a screenshot to know whether a click worked.
- **Few round trips.** `batch` runs up to 50 steps in one call, `after_read` returns the next page with fresh IDs,
  `read` with `since` returns only the changes.
- **Bounded and safe.** Only programs on the allowlist are visible; every call has a hard time budget; passwords are
  never returned or logged. The whole tool schema is 11.7 KB.

## Two modes

| | Local unprivileged (`kraft.exe mcp`) | Elevated / remote server |
|---|---|---|
| Setup | extract the zip, one line of client config | installer, scheduled task, SSH bridge |
| Runs as | your user, inside the MCP client's process tree | an elevated agent in your desktop session behind a named pipe |
| Can operate | programs at your integrity level | also elevated programs: installers, `mmc.exe` run as administrator |
| Controller | the same machine | the same machine or a Linux host over SSH |
| Details | [docs/REMOTE.md](docs/REMOTE.md#local-unprivileged-mode-kraftexe-mcp) | [docs/REMOTE.md](docs/REMOTE.md#elevated--remote-server-mode) |

Windows blocks input and UI Automation from a lower to a higher integrity level, so an unprivileged server cannot
operate an elevated window. kraft says so at once (`foreign_integrity`) instead of timing out.

## How it compares

Measured on one Windows 11 VM with the [benchmark suite](bench/) (12 tasks, 5 runs each, all three as local stdio MCP
servers, every result checked outside the tool). Full tables, versions and commands: [docs/BENCHMARKS.md](docs/BENCHMARKS.md).

| | cua-kraft | agent-desktop 1.4.1 | Cua Driver 0.82.1 |
|---|---|---|---|
| Runs passed (12 tasks × 5) | **60 of 60** | 45 of 60 | 45 of 60 |
| WinForms button that opens a modal dialog | **1.20 s** | fails (`TIMEOUT`) | fails (UIA provider did not answer) |
| Certificates snap-in (MMC): list root CAs | **2.75 s** | 20.36 s | fails (UIA provider did not answer) |
| Event Viewer: read the System log | **2.99 s** | 9.53 s | 9.35 s (0 of 5 in a second run) |
| Select row 1500 of a 2000-row list view | **0.28 s** | fails (node budget) | 1.71 s |
| Menu bar path View > Sort > By size | **0.69 s** | 2.13 s | fails (menu items not in its view) |
| Context menu of a list row | 1.87 s | fails (right click needs physical input) | **0.54 s** |
| Type, tick, Save in a form | 1.39 s | 1.86 s | **0.48 s** |
| File Explorer: rename a file | 1.85 s | 1.59 s | **0.49 s** |
| `tools/list` size | 11.7 KB (20.7 KB in the run) | 43.8 KB | 7.3 KB |

Medians of 5 runs. Cua Driver is the fastest on simple steps: it returns as soon as its actions are sent, while
kraft waits until it has seen the effect. agent-desktop and Cua Driver are cross-platform and also drive browsers and
Electron apps, which this suite does not test; cua-kraft is Windows only and built for the classic desktop. The run
used the previous, larger tool schema; this version lists the same tools in 11.7 KB.

## Tools

| Tool | What it does |
|---|---|
| `windows`, `read`, `find` | List allowed windows, read bounded UI trees (short IDs like `e12`), or query controls by selector. |
| `act`, `menu` | Invoke, click, toggle, select, set values and dates, type into edits and consoles; whole menu and context-menu paths in one call. |
| `verify`, `wait` | Check several conditions in one call; wait on the machine for elements, windows or changes. |
| `batch` | Up to 50 steps in one call, with an optional read of the result. |
| `launch`, `close`, `kill` | Start allowed programs, close windows politely, stop only processes kraft started. |
| `screenshot`, `record` | DPI-correct window or desktop images; an action recorder that writes an HTML/Markdown step report. |

Reference and application notes: [docs/TOOLS.md](docs/TOOLS.md).

**Optional: Cua Driver passthrough.** With `"passthrough": true` in `config.json`, tool names kraft does not know are
forwarded to a local [Cua Driver](https://github.com/trycua/cua) (pixel clicks for canvas UIs, browsers), behind a
default deny list. It is off by default and not needed for anything above.

## Elevated setup (Windows x64)

Requires Windows 11 or Windows Server 2022/2025 and an administrator account that owns the interactive desktop.

1. **Install.** In an **elevated** PowerShell inside the extracted release folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install\install-local.ps1 -Zip <path>\cua-kraft-<version>-win-x64.zip -Sha256 <sha256>
   ```
   Installs to `C:\Tools\cua-kraft` (admin-only), registers the on-demand task `cua-kraft-agent`, and writes a minimal
   `config.json` allowing only `mmc.exe`. (If `C:\Tools` already exists with user-write permissions, pass
   `-BaseDir C:\KraftTools`.)

2. **Enable the local SSH bridge (once).** The agent's named pipe only accepts elevated callers, so a key-restricted
   localhost SSH login bridges your unprivileged MCP client to `kraft.exe bridge` (elevated PowerShell):
   ```powershell
   Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
   Start-Service sshd; Set-Service sshd -StartupType Automatic
   $cfg = 'C:\ProgramData\ssh\sshd_config'
   Set-Content $cfg (@('ListenAddress 127.0.0.1') + (Get-Content $cfg)); Restart-Service sshd
   New-Item -ItemType Directory -Force "$env:USERPROFILE\.ssh" | Out-Null
   ssh-keygen -t ed25519 -f "$env:USERPROFILE\.ssh\kraft_ed25519"   # empty passphrase for BatchMode
   $k = Get-Content "$env:USERPROFILE\.ssh\kraft_ed25519.pub"
   if ($k) { Add-Content C:\ProgramData\ssh\administrators_authorized_keys ('command="C:\Tools\cua-kraft\bin\kraft.exe bridge",no-pty,no-port-forwarding,no-agent-forwarding,no-X11-forwarding ' + $k) }
   icacls C:\ProgramData\ssh\administrators_authorized_keys /inheritance:r /grant "*S-1-5-32-544:F" "*S-1-5-18:F"
   ```
   Skip the `ListenAddress` line if `sshd` is already configured. Because this local key has no passphrase, use it only
   on a single-user machine and keep `allow`/`launch` small (see [docs/SECURITY.md](docs/SECURITY.md)).

3. **Connect your MCP client** with the snippet printed by `install-local.ps1`:
   ```json
   {"mcpServers": {"kraft": {"command": "ssh", "args": [
     "-T", "-i", "<path-to-home>\\.ssh\\kraft_ed25519",
     "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new", "<user>@127.0.0.1"
   ]}}}
   ```

## Documentation

- **Tools and application notes:** [docs/TOOLS.md](docs/TOOLS.md)
- **Benchmarks:** [docs/BENCHMARKS.md](docs/BENCHMARKS.md) and [bench/](bench/)
- **Modes, architecture and remote Linux controller:** [docs/REMOTE.md](docs/REMOTE.md)
- **Security model and uninstall:** [docs/SECURITY.md](docs/SECURITY.md)
- **Configuration, profiles (`config.d`) and extensions:** [CUSTOMIZING.md](CUSTOMIZING.md) and [examples/](examples/)
- **Contributing, tests and changelog:** [docs/CONTRIBUTING.md](docs/CONTRIBUTING.md), [tests/live/README.md](tests/live/README.md), [CHANGELOG.md](CHANGELOG.md)

## License

MIT, see [LICENSE](LICENSE). Written with substantial AI assistance (Claude) and tested on real Windows machines;
issues and PRs welcome. Release packages bundle third-party components, see
[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt). Unofficial, independent project; not affiliated with or endorsed by
Cua AI, Inc. or Vercel.

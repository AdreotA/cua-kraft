# cua-kraft

**An MCP server that lets AI agents operate Windows desktop applications through UI Automation instead of screenshots and mouse clicks — in the background, with every action verified.**

![Exporting a certificate through the Certificate Export Wizard via cua-kraft](docs/demo.gif)

<sub>Unofficial independent project that also works alongside [Cua Driver](https://github.com/trycua/cua) (not affiliated with or endorsed by Cua AI, Inc.).</sub>

## Why cua-kraft?

- **No pixels or mouse clicks:** Reads the UI Automation tree (and Win32 controls natively where UIA falls short), addresses elements by name or ID, and acts without stealing focus.
- **Verified effects:** Every action reports what actually happened (`changed`, `window_opened`, `window_closed`, `dialog_opened`, `unchanged`, `blocked`, ...).
- **Safe by default:** Only programs in `allow` are visible and operable; passwords never leave the agent or enter logs; every call has a hard timeout.
- **Single MCP endpoint:** Unknown tool names can be forwarded to Cua Driver (`passthrough`, with a default deny list for risky tools) so pixel clicks remain available for canvas UIs.

## Tools at a glance

| Tool | What it does |
|---|---|
| `windows`, `read`, `find` | List allowed windows, read bounded UI trees (with short IDs like `e12`), or query controls by selector. |
| `act`, `menu` | Invoke buttons, toggle checkboxes, select rows/tabs, set text/dates, or run full menu/context-menu paths in one call. |
| `verify` | Check several conditions (element state, value, window open/closed) in one call; `read` with `since` returns only changes. |
| `wait`, `close`, `launch`, `kill` | Wait for windows/elements, close politely, start configured programs, and stop only processes started by kraft. |
| `screenshot` | DPI-correct window or desktop capture (screen crop or `PrintWindow`), with optional redaction filters. |

## Quick start without administrator rights

Extract the release zip anywhere and point your MCP client at `kraft.exe`:

```json
{"mcpServers": {"kraft": {"command": "C:\\path\\to\\kraft.exe", "args": ["mcp", "--allow", "notepad.exe,mmc.exe"]}}}
```

`kraft.exe mcp` runs as your user (no admin, no `sshd`, no scheduled task). It cannot operate programs that run elevated;
for those use the elevated setup below. Details: [`docs/REMOTE.md`](docs/REMOTE.md).

## Quick start, elevated (Windows x64)

Requires Windows 11 or Windows Server 2022/2025, an MCP client with stdio support (e.g. Claude Desktop), and an administrator account that owns the interactive desktop.

1. **Install.** Download `cua-kraft-<version>-win-x64.zip` from [Releases](https://github.com/AdreotA/cua-kraft/releases), verify its SHA-256 (`Get-FileHash`), extract it, and run in an **elevated** PowerShell inside the extracted folder:
   ```powershell
   powershell -ExecutionPolicy Bypass -File .\install\install-local.ps1 -Zip <path>\cua-kraft-<version>-win-x64.zip -Sha256 <sha256>
   ```
   Installs to `C:\Tools\cua-kraft` (admin-only), registers the on-demand task `cua-kraft-agent`, and writes a minimal `config.json` allowing only `mmc.exe`. (If `C:\Tools` already exists with user-write permissions, pass `-BaseDir C:\KraftTools`.)

2. **Enable the local SSH bridge (once).** Because the agent's named pipe only accepts elevated callers, a key-restricted localhost SSH login bridges your unprivileged MCP client to `kraft.exe bridge` (elevated PowerShell):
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
   Skip the `ListenAddress` line if `sshd` is already configured. Because this local key has no passphrase, use it only on a single-user machine and keep `allow`/`launch` small (see [`docs/SECURITY.md`](docs/SECURITY.md)).

3. **Connect your MCP client.** Add the snippet printed by `install-local.ps1` to your client config (e.g. `claude_desktop_config.json`), restart the client, and ask it to *"launch certmgr and list my personal certificates"*:
   ```json
   {"mcpServers": {"kraft": {"command": "ssh", "args": [
     "-T", "-i", "<path-to-home>\\.ssh\\kraft_ed25519",
     "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=accept-new", "<user>@127.0.0.1"
   ]}}}
   ```

## Documentation

- **Tools, passthrough & application notes:** [`docs/TOOLS.md`](docs/TOOLS.md)
- **Benchmarks (vs. Cua Driver):** [`docs/BENCHMARKS.md`](docs/BENCHMARKS.md)
- **Architecture & remote Linux controller:** [`docs/REMOTE.md`](docs/REMOTE.md)
- **Security model & uninstall:** [`docs/SECURITY.md`](docs/SECURITY.md)
- **Configuration, profiles (`config.d`) & extensions:** [`CUSTOMIZING.md`](CUSTOMIZING.md) and [`examples/`](examples/)
- **Contributing, live tests & changelog:** [`docs/CONTRIBUTING.md`](docs/CONTRIBUTING.md), [`tests/live/README.md`](tests/live/README.md), [`CHANGELOG.md`](CHANGELOG.md)

## License

MIT — see [`LICENSE`](LICENSE). Written with substantial AI assistance (Claude) and tested on real Windows machines; issues and PRs welcome. Release packages bundle third-party components, see [`THIRD-PARTY-NOTICES.txt`](THIRD-PARTY-NOTICES.txt).

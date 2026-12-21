# Architecture and remote use

cua-kraft has two modes that share the same engine and tools:

| | Local unprivileged mode | Elevated / remote server mode |
|---|---|---|
| Start | `kraft.exe mcp` as the MCP client's stdio server | `kraft.exe bridge` (via SSH) to `kraftw.exe serve` (scheduled task) |
| Rights | the calling user, at its own integrity level | administrator, elevated |
| Needs | nothing but the extracted package | admin install, OpenSSH server, scheduled task, SSH key |
| Can operate | programs of the same user at the same or a lower level | also elevated programs (installers, admin consoles) |
| Configuration | `%LOCALAPPDATA%\cua-kraft\config.json` (optional) and `--allow` | `config.json` next to `bin\`, writable only by administrators |

## Local unprivileged mode (`kraft.exe mcp`)

`kraft.exe mcp` speaks MCP on stdin/stdout inside the MCP client's process tree. It needs no administrator rights,
no OpenSSH server, no scheduled task and no key.

```json
{"mcpServers": {"kraft": {"command": "C:\\path\\to\\kraft.exe", "args": ["mcp", "--allow", "notepad.exe,mmc.exe"]}}}
```

- `--allow a.exe,b.exe` adds process names or wildcard patterns to the allow list (like `allow` in `config.json`; `deny`
  still wins). `--config-dir <dir>` moves configuration and log (default `%LOCALAPPDATA%\cua-kraft`, log in `logs\agent.log`).
  `config.json` there is optional and read again when it changes.
- `launch` starts configured programs, and in this mode also programs of the Windows folder by file name when their
  process is allowed: `{"name": "notepad.exe"}`, or `{"name": "certmgr.msc"}` with `mmc.exe` allowed. A program whose
  manifest asks for elevation (like `mmc.exe`) is started as invoker (`run_as_invoker: true` in the result).
- Windows blocks input and UI Automation from a lower integrity level (UIPI). A window of an elevated program
  ("Run as administrator") is listed with `foreign: true`, and `read`/`act` on it fail at once with
  `code: "foreign_integrity"`, `agent_elevated: false` and a `hint`, instead of timing out. Use the elevated mode for
  installers and other elevated programs.
- Passthrough to cua-driver is off unless `config.json` sets `"passthrough": true` (as in the elevated mode); the
  cua-driver process then has to run at the agent's own integrity level and under the same account.
- The process ends when the client closes stdin. Programs it started keep running and do not inherit its stdio handles.

## Elevated / remote server mode

The original mode, unchanged: an elevated agent behind a named pipe, reached through an SSH-launched bridge from the
same machine or a Linux controller.

```
MCP client (Claude Desktop, ...)                  Windows (user session, elevated)
  ssh admin@127.0.0.1 ─────┐
Linux controller           ├──► kraft.exe bridge ──named pipe──► kraftw.exe serve ── UIA3 / Win32 ──► applications
  kraft-call.py / ssh ─────┘   (stdio ⇄ pipe, starts           (MCP server, allowlist,
                                 the agent on demand)            time limits, redacted log)
```

- **Agent** (`agent/`, C#/.NET 8, compiled ahead of time to native win-x64 programs, no .NET runtime on the target): `kraftw.exe serve` runs in the interactive user session,
  started on demand by a scheduled task and ended after an idle period. It speaks MCP (JSON-RPC, one message per line)
  on the named pipe `\\.\pipe\<instance>`, which only the same user at high integrity can open. No network port.
- **Bridge**: `kraft.exe bridge` connects stdio to the pipe and verifies that the pipe server is the elevated agent
  from its own folder. It runs inside an SSH logon of an administrator (elevated), from the same machine or another.
- **Controller** (`vps/`, Python 3, standard library only): `kraft-call.py` for shell use with a per-host session daemon,
  `kraft-remote.sh` as a stdio MCP server for MCP clients. Hosts come from `hosts.json` (see [`examples/hosts.json`](../examples/hosts.json)).

## Remote use from a Linux controller

1. **Build** on a Windows machine with the .NET 8 SDK and the C++ build tools, from the repository folder: `install/build.ps1 -Root .`, or from Linux with
   `KRAFT_BUILD_HOST=user@buildpc install/build-remote.sh` (uploads sources, builds, fetches `dist/cua-kraft-<version>.zip`).
2. **Install** on the target (admin account, OpenSSH server): `install/deploy.sh admin@target`. Installs to
   `C:\Tools\cua-kraft` (admin-only ACL), verifies package and installer by SHA-256 and registers the task
   `cua-kraft-agent`. A default `config.json` allows only `mmc.exe`. The base folder and all its parents must not be
   deletable or writable by non-admins (checked before every install; missing levels are created admin-only).
3. **Configure the controller**: copy [`examples/hosts.json`](../examples/hosts.json) to `vps/hosts.json` or `~/.config/cua-kraft/hosts.json`.
4. **Use**:
   ```bash
   vps/kraft-call.py pc1 list
   vps/kraft-call.py pc1 launch '{"name":"certmgr"}'
   vps/kraft-call.py pc1 read '{"window":{"title_contains":"certmgr"}}'
   vps/kraft-call.py pc1 act '{"window":HWND,"target":{"role":"TreeItem","name":"Personal"},"action":"expand"}'
   vps/kraft-call.py pc1 screenshot '{"window":HWND}' --out /tmp/w.png
   pass show test-account | vps/kraft-call.py pc1 act '{"window":HWND,"target":{"aid":"101"},"action":"set_value","secret":true}' --secret-stdin text
   ```

## Requirements

- **Target:** Windows x64 (used on Windows 11, Windows Server 2022 and 2025); the elevated mode also needs the OpenSSH server.
- **Build (only when not using a release package):** a Windows machine with the .NET 8 SDK and the C++ build tools
  (Visual Studio Build Tools, workload "Desktop development with C++"; the programs are compiled ahead of time).
- **Optional Linux controller:** Python 3, OpenSSH client and, for the session daemon, `systemd --user`.
- **Tested local MCP clients:** Claude Desktop, [MCP Inspector](https://github.com/modelcontextprotocol/inspector) (CLI, `--config`) and [mcpc](https://github.com/apify/mcpc).

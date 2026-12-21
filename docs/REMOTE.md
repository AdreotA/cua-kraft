# Architecture and remote use

## How it works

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

- **Target:** Windows x64 with OpenSSH server (used on Windows 11, Windows Server 2022 and 2025).
- **Build (only when not using a release package):** a Windows machine with the .NET 8 SDK and the C++ build tools
  (Visual Studio Build Tools, workload "Desktop development with C++"; the programs are compiled ahead of time).
- **Optional Linux controller:** Python 3, OpenSSH client and, for the session daemon, `systemd --user`.
- **Tested local MCP clients:** Claude Desktop, [MCP Inspector](https://github.com/modelcontextprotocol/inspector) (CLI, `--config`) and [mcpc](https://github.com/apify/mcpc).

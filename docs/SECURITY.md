# Security model and uninstall

## Security model

- **Allowlist:** kraft's own tools only read and operate windows of processes in `allow`; other windows appear only as a
  count, and when asked for a process by name (`process`) as process name and count (never title or content).
  - Two switches can widen this, and both are **off by default** (explicit opt-in in `config.json`, which only an
    administrator can change in the elevated mode):
  - `"desktop_capture": true` lets `screenshot` with `desktop:true` show the whole screen, including windows outside
    `allow`.
  - `"passthrough": true` forwards unknown tool names to Cua Driver. Forwarded tools are **not** limited by `allow` and
    their images do not pass kraft's image filters; `passthrough_deny` still blocks risky ones (process start/kill,
    clipboard, driver configuration, installers) and can be extended (see [`CUSTOMIZING.md`](../CUSTOMIZING.md)).
  - Until version 0.11 both were on by default. A `config.json` without these keys now gets them off: add them
    explicitly to keep the old behaviour.
- **Local unprivileged mode (`kraft.exe mcp`):** runs as the calling user at its own integrity level, so it can do
  nothing that user could not do already; Windows (UIPI) keeps it away from elevated programs, which it reports as
  `foreign_integrity` instead of timing out. Its `config.json` lives in the user's own profile
  (`%LOCALAPPDATA%\cua-kraft`) and is therefore changeable by any program of that user: the allowlist limits what an
  MCP client may touch, it is not a boundary against other software of the same user.
- **Admin-only program folder:** The program folder and all its parents are verified to be admin-only before every
  install (`install/safe-base.ps1`), so a non-elevated process cannot swap the binaries that SSH logins and the elevated
  task start.
- **Immutable configuration over MCP:** `config.json` and `config.d\*.json` live in the admin-only program folder and
  cannot be modified through MCP.
- **Secrets:** Password field values never leave the agent; secrets are passed via stdin only (`--secret-stdin`) and
  kept out of results and logs. The agent log masks every string in arguments marked `"secret": true` (whatever the
  field is called) and every occurrence of such a value elsewhere in the log line.
- **Runtime hardening:** The scheduled task starts the agent through `kraft-start.exe` (native, compiled ahead of time,
  so no .NET runtime is loaded in the starter), which strips `.NET` runtime variables (`CORECLR_`, `COR_`, `COMPLUS_`,
  `DOTNET_`) that a non-elevated process could plant. The agent and the bridge are compiled ahead of time as well:
  they load no .NET runtime, no managed assemblies from disk and no profiler or startup hook. It replaces `start-agent.vbs` (VBScript is being removed from
  Windows).
- **Forwarding to Cua Driver:** Before each forwarded call the agent checks the process serving the `cua-driver` pipe:
  full path (`upstream_path`), elevated, same account as the agent, valid Authenticode signature. A program with the
  same file name elsewhere or under another account receives nothing.
- **Installer:** Every `icacls` call is checked; if the program folder cannot be secured, the installation stops with
  the reason instead of continuing with open rights.
- **Local quick-start SSH key:** The local quick start reaches the agent with a passphrase-less SSH key restricted to
  `kraft.exe bridge`. Any program running under your Windows account can use it and operate the allowlisted programs
  **elevated** (with MMC snap-ins such as Services that amounts to administrator access in practice). Use the local
  quick start only on a single-user machine without untrusted software, keep `allow` small, and remove `services` from
  `launch` in `config.json` if you do not need it. The remote setup ([`REMOTE.md`](REMOTE.md)) keeps the key on the
  controller instead.
- **Recordings:** The action recorder (`record`) stores window images of allowlisted programs only (they go through the
  same capture path and capture filters as `screenshot`) in `<root>\recordings`, a folder readable only by the agent's
  account, SYSTEM and Administrators (no inherited Users access). Secret input (`"secret": true`, password fields) is
  never written as text, and the field is blacked out in the after image and in every later image while its window
  exists (the field keeps showing the text); if its position is unknown, no image overlapping that window is kept.
  The field is tracked relative to its window: if the dialog re-lays out its controls, check the report before sharing. Forwarded Cua Driver calls appear as text-only steps. Switch the recorder off with `"recording": false`.
  Delete recordings you no longer need: they may show anything those windows showed.
- **Deadlines:** Every call runs on its own worker thread with a deadline; hung UI providers lead to `timeout`, not a
  stuck agent.

## Uninstall (local Windows setup)

Run in an **elevated** PowerShell:

1. Remove the scheduled task and stop the agent:
   ```powershell
   Unregister-ScheduledTask cua-kraft-agent -Confirm:$false
   Stop-Process -Name kraftw -ErrorAction SilentlyContinue
   ```
2. Delete `C:\Tools\cua-kraft` (or your chosen `-BaseDir` instance folder).
3. Remove the `kraft.exe bridge` line from `C:\ProgramData\ssh\administrators_authorized_keys` and delete the key files
   `~\.ssh\kraft_ed25519*`.
4. Optional: remove OpenSSH Server if you installed it only for kraft:
   ```powershell
   Remove-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
   ```

# Customizing cua-kraft

Everything site-specific lives outside the core: on the Windows machine (configuration and profiles), on the
controller (hosts, SSH settings) and in extension files. The core files never need to change for a new site or a new
application. This keeps a private customization branch mergeable at any time (see "Keeping your customization
separate" below).

| What | Where | Section |
|---|---|---|
| Allowed programs, launch entries, limits | `<base>\<instance>\config.json` on the target | [Configuration](#configuration) |
| Per-application settings (allowlist, launch, rules) | `<base>\<instance>\config.d\*.json` on the target | [Profiles](#profiles-configd) |
| Forwarded-tool deny list | `passthrough_deny` in `config.json` / profiles | [Deny list](#deny-list-for-forwarded-tools) |
| Redaction and other feature rules | own section in a profile, read by an extension | [Rules for extensions](#rules-for-extensions-eg-redaction) |
| New tools, new `act` actions, image filters | `agent/ext/*.cs` | [Extensions](#extensions) |
| Hosts, SSH key, log folder | `hosts.json` on the controller | [Controller](#controller-hostsjson) |
| Install folder, build machine | `install/local.env` | [Build and install](#build-and-install-settings) |

## Configuration

`config.json` sits one level above `bin` in the program folder (default `C:\Tools\cua-kraft`), which only
administrators can write. The agent reads it at start-up; restart the agent (end `kraftw.exe` or wait for the idle
exit) after a change. Template: [`examples/config.json`](examples/config.json).

| Key | Default | Meaning |
|---|---|---|
| `instance` | `cua-kraft` | Name of pipe (`\\.\pipe\<instance>`), scheduled task (`<instance>-agent`) and folder. Must match the folder name. |
| `allow` | `[]` | Process names or wildcard patterns (e.g. `mmc.exe`, `*setup*.exe`, `unins*.exe`) whose windows kraft tools may read and operate. Wildcards need at least 2 literal characters before the extension. |
| `deny` | `[]` | Process names or wildcard patterns (e.g. `keepass.exe`, `mstsc.exe`) that are **always** blocked — overrides `allow`, `allow_paths`, `allow_children` and `allow_all`. Profiles in `config.d` may only add entries. |
| `allow_all` | false | Blocklist mode (`config.json` only): allow all processes except those in `deny` (and UIPI-protected SYSTEM processes). Useful for lab/test VMs; `launch` stays separately restricted. |
| `allow_children` | false | `config.json` only: automatically allow child processes (up to depth 4) spawned by an allowed or `launch`-started process (e.g. an installer unpacking a temp setup), unless in `deny`. |
| `launch` | `{}` | Name → command line array for the `launch` tool (an entry without arguments can also be started by its full path). Nothing else can be started except by `allow_paths` rules with `launch`. |
| `idle_minutes` | 15 | Agent exits after this idle time; the bridge restarts it on demand. |
| `desktop_capture` | false | Allow `screenshot` with `desktop:true` (the whole screen, including windows outside `allow`). Explicit opt-in. |
| `recording` | true | Allow the action recorder (`record`). Recordings contain window images; they are kept in `<root>\recordings`. |
| `passthrough` | false | Forward unknown tools to Cua Driver. Forwarded tools are not limited by `allow`. Explicit opt-in. |
| `passthrough_deny` | see below | Forwarded tools that are blocked. |
| `upstream_pipe`, `upstream_timeout_ms` | `cua-driver`, 180000 | Pipe and timeout for forwarding. |
| `upstream_path` | `%LOCALAPPDATA%\Programs\Cua\cua-driver\bin\cua-driver.exe` of the agent's account | Full path the process serving the pipe must have; it must also run elevated under the agent's account. |
| `upstream_allow_unsigned` | false | Accept an unsigned `cua-driver.exe` (self-built); an invalid signature is never accepted. |
| `uia_connection_ms`, `uia_transaction_ms` | 2000, 3000 | UI Automation timeouts. |

Without `config.json` no program is allowed (`allow` and `launch` are empty) and the defaults above apply:
`screenshot` with `desktop:true` and forwarding to Cua Driver stay off. `install.ps1` creates a minimal one on first install.

## Profiles (`config.d`)

Put one file per application or purpose into `<base>\<instance>\config.d\`, e.g. `config.d\50-notepad.json`.
Files load in ordinal name order after `config.json`. Example: [`examples/config.d/50-notepad.json`](examples/config.d/50-notepad.json).

Changed, added or removed files count from the next call on (the agent compares names, sizes and times before each
call and reads them again; no restart). A file that cannot be read keeps the previous configuration (without its
`allow_paths` rules) and every call reports it until the file is fixed. `instance` and `upstream_pipe` still need a restart.

Rules (enforced at start-up and on every reload; at start-up a violation stops the agent with a message in `logs\agent.log`):
- `allow` entries (exact names or wildcard patterns) are added to the allowlist.
- `deny` entries are **added** to the blocklist (overrides `allow`, `allow_paths`, `allow_children`, `allow_all`; a profile can only tighten it).
- `launch` entries are added; if a name is already taken, the first definition stays and a different second one is reported
  (`launch_ignored` in `windows`, also in the log).
- `passthrough_deny` entries are **added** to the deny list. A profile can only tighten it, never loosen it.
- Core switches (`instance`, `upstream_*`, `passthrough`, `desktop_capture`, `recording`, `idle_minutes`, `uia_*`, `allow_all`, `allow_children`) are only valid
  in `config.json`.
- Any other top-level key is a section for an extension (see below).

### Allow by folder and file name pattern (`allow_paths`)

Off by default. A file (config.json or a profile) turns it on with rules like:

```json
{ "allow_paths": [
    "C:\\Program Files\\Vendor\\**\\Setup*.exe",
    { "path": "C:\\Installers\\windowsdesktop-runtime-*.exe", "launch": true }
] }
```

- A string rule makes windows of matching processes visible and operable like an `allow` entry; with `"launch": true`
  the file can also be started with `launch {"path": "<full path>"}` (no arguments).
- Wildcards (`*`, `?`) only in the file name, which must end in `.exe`. In the folder part only a single `**` as the last
  folder (any depth below the fixed folder before it, the stem). The stem needs at least one folder below the drive root;
  no UNC paths, no `.`/`..`; paths with a data stream (`:`) or an 8.3 short name (`~`) never match.
- A rule only counts while normal users cannot change what it allows: the stem and every folder from it down to the file,
  and the file itself, must not grant write, delete or permission changes to anyone but SYSTEM, Administrators and
  TrustedInstaller (also no "write attributes"), must not be owned by another account and must not be links; the stem's
  parent folders must not be deletable or re-permissioned by normal users, the drive root must not let them delete its
  children or change its permissions. The drive must be a fixed local disk with permissions (no USB stick, network or
  FAT drive), and the volume must be the same as when the rule was loaded (another disk under the same letter does not count). The agent runs elevated: a rule on a folder users can write to would let
  them run code elevated. Checked when the configuration is loaded (stem; a failing rule is ignored, logged and listed
  in `windows` as `allow_paths_ignored`) and for each file (cached 30 s; before every `launch` without cache).
- Typical refusals: secondary drives (`D:\`) give Authenticated Users "Modify" by default, and folders created without
  elevation are owned by the user. Fix with `icacls <folder> /inheritance:r /grant:r *S-1-5-32-544:(OI)(CI)F *S-1-5-18:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX`
  and `icacls <folder> /setowner *S-1-5-32-544` (elevated), or use a folder under `C:\Program Files`.
- Child processes an installer unpacks into `%TEMP%` (user-writable) never match; allow them by name if needed.
- Only the path to the executable is checked: a program that loads plug-ins or DLLs from a subfolder users can write to
  still runs their code elevated. Allow only folders whose whole tree is protected.
- If a changed file cannot be read, the previous configuration stays, but all `allow_paths` rules are suspended and every
  call reports the error until the file is fixed.

The start line in `agent.log` lists the files that were loaded (`files=`) and the loaded extensions.

Example for installers: [`examples/config.d/60-installer.json`](examples/config.d/60-installer.json) allows
`msiexec.exe` (MSI wizards) and common setup process names (`setup.exe`, `install.exe`, `installer.exe`,
`unins000.exe`). Vendor setups often run under their own name (e.g. `<product>-setup.exe`, Inno Setup
`<name>.tmp`); `windows {"process": "<name>"}` then reports in `hidden_matches` whether that process has hidden windows. Remove the profile again when the installation is done if you do not want installer windows visible.

## Deny list for forwarded tools

Default, when `config.json` has no `passthrough_deny`: `kill_app`, `launch_app`, `clipboard_read`, `clipboard_write`,
`get_config`, `set_config`, `install_extension`, `install_ffmpeg`. An explicit list in `config.json` replaces the
default (also `[]`); profiles add to it. Blocked tools are hidden from `tools/list` and return `not_allowed`.

## Rules for extensions (e.g. redaction)

Feature settings live in their own top-level section. An extension reads all values of its section, from
`config.json` and every profile, in load order:

```csharp
foreach (var (file, value) in Config.Sections("redact")) { /* value is a JsonNode */ }
```

A redaction feature, for instance, would read rules like this from a profile:

```json
{ "redact": [ { "process": "msedge.exe", "aid": "secret" } ] }
```

and apply them in an image filter (next section). Pick a section name that is unique to your feature. Document the
section format next to the extension.

## Extensions

Extensions are C# files in `agent/ext/`. They are compiled into the agent and discovered at start-up; no core file
needs to change. Interfaces are in [`agent/Extensions.cs`](agent/Extensions.cs); a complete example with all three
kinds is [`examples/ext/ExampleExtension.cs`](examples/ext/ExampleExtension.cs) (copy it to `agent/ext/` to try it).

| Interface | Adds | Notes |
|---|---|---|
| `IKraftTool` | a new MCP tool | `Name`, `Schema` (MCP tool entry), `Budget(args)` in ms, `Run(args)`. Runs on an MTA worker thread with the core's deadline handling. Throw `ToolError(code, message)` for errors. May not reuse a core tool name. |
| `IActAction` | a new `act` action | Gets an `ActContext` with window, resolved element and arguments. Return the method name and set `Want` (state check) or `Unverifiable`; the core then verifies the effect and builds the result. |
| `ICaptureFilter` | processing of every image of kraft's own `screenshot` tool | Gets the full-resolution bitmap, the window (`null` for `desktop:true`) and its screen rectangle before scaling and encoding. Add result fields (e.g. `redacted`). If a filter throws, no image is returned (`filter_failed`). Images of forwarded Cua Driver tools (e.g. `get_window_state`) do **not** pass through filters: a redaction feature must also deny those tools or handle them. |

Helpers: `Uia`, `Capture`, `Wins` and `Native` are `partial` classes, so an extension can add
`static partial class Uia { ... }` and use their internal helpers (pattern access, element rectangles, native
handles) without editing them. Keep one feature per file (or subfolder of `agent/ext`).

Minimal tool:

```csharp
namespace Kraft;
using System.Text.Json.Nodes;

sealed class HelloTool : IKraftTool
{
    public string Name => "hello";
    public JsonObject Schema => new() { ["name"] = Name, ["description"] = "Says hello.",
        ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() } };
    public JsonObject Run(JsonObject args) => new() { ["hello"] = Environment.MachineName };
}
```

Build and deploy as usual; `kraft-call.py <host> list` shows the new tool.

## Controller (`hosts.json`)

`vps/kraft-call.py` and `vps/kraft-remote.sh` read the first file that exists: `$KRAFT_HOSTS`,
`vps/hosts.json` (next to the script), `~/.config/cua-kraft/hosts.json`. Template: [`examples/hosts.json`](examples/hosts.json).

| Key | Meaning |
|---|---|
| `ssh_key` | Private key for SSH (optional; otherwise ssh defaults/agent). |
| `log_dir` | Call log `kraft-call.jsonl` and daemon logs (default `~/.local/state/cua-kraft`). |
| `run_dir` | Socket folder if `/run/user/<uid>` is missing (default `<log_dir>/run`). |
| `hosts.<name>.user`, `.address` | SSH login. |
| `hosts.<name>.root` | Program folder on the target (default `C:\Tools\cua-kraft`); the bridge command is derived from it. |
| `hosts.<name>.bridge` | Full bridge command instead of `root`. |
| `hosts.<name>.ssh_options` | Extra ssh arguments (port, ProxyCommand, HostKeyAlias). |

`vps/kraft-call.py hosts` shows the file in use and the resolved hosts. For an MCP client, configure
`vps/kraft-remote.sh <host>` as a stdio server.

## Build and install settings

`install/deploy.sh` and `install/build-remote.sh` read `install/local.env` if it exists (template:
[`examples/local.env`](examples/local.env)): `KRAFT_BASEDIR` (Windows folder for instances, default `C:\Tools`),
`KRAFT_SSH_KEY`, `KRAFT_BUILD_HOST`, `KRAFT_BUILD_ROOT`, `KRAFT_BUILD_DIR`. Non-empty values from the environment
take precedence over `local.env`; an empty variable (e.g. `KRAFT_BASEDIR=`) counts as unset.

**Base folder safety.** Before every install, `deploy.sh` runs `install/safe-base.ps1` on the target: missing levels of the base
folder are created one by one with an admin-only ACL; an existing one is accepted only if no non-admin can delete, rename,
re-permission or take ownership of it or any parent folder, or create entries in it. Otherwise the install stops with
`Base folder unsafe: <folder>: <account> <rights>`. Folders created by an admin directly under `C:\` inherit
"Authenticated Users: Modify" and fail this check; fix with e.g.
`icacls <folder> /inheritance:r /grant:r *S-1-5-32-544:(OI)(CI)F *S-1-5-18:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX`
and `icacls <folder> /setowner *S-1-5-32-544` (check first what else lives in that folder). `KRAFT_INSTANCE` selects a separate
instance (own folder, pipe, task and log), e.g. for a test installation next to the production one:

```
KRAFT_INSTANCE=kraft-test install/deploy.sh admin@pc1
```

The test instance needs its own `config.json` with `"instance": "kraft-test"` (created on first install).

## Keeping your customization separate

Recommended branch model for a private setup:
- `main` holds the core only (this repository).
- A customization branch is based on `main` and only **adds** files (branch names for its PRs must not start with
  `<custom-branch>/`, git cannot store `x` and `x/y` side by side): `vps/hosts.json`, `install/local.env`
  (both ignored on `main`, add them with `git add -f`), copies of your target configs and profiles, own deploy
  helpers, notes and reports.
- Core changes are made on `main` (or feature branches from `main`) and merged into the customization branch, never
  the other way round.
- Extra CI tests for the customization branch go into `ci/extra-tests.sh` (only on that branch); the workflow runs
  it if present.
- Check: `git diff --name-only --diff-filter=MD main...<custom-branch>` must be empty. Then merging `main` never
  conflicts.

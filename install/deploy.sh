#!/usr/bin/env bash
# Copy a finished package (dist/) to a Windows machine and install it.
# Usage: [KRAFT_INSTANCE=<name>] install/deploy.sh <user@host> [ssh-options...]   e.g. install/deploy.sh admin@192.0.2.10
# Settings (environment or install/local.env, see examples/local.env):
#   KRAFT_INSTANCE  instance, default cua-kraft: program folder <KRAFT_BASEDIR>\<name>, pipe and task <name>-agent
#   KRAFT_BASEDIR   Windows folder for instances, default C:\Tools (no spaces)
#   KRAFT_SSH_KEY   private key for ssh/scp (empty = ssh default or ssh-agent)
# Upload only into the admin folder (created and secured by script beforehand); install.ps1 is uploaded and verified
# via SHA-256 before it runs; install.ps1 verifies the ZIP and starter in the admin folder stage.
set -euo pipefail
cd "$(dirname "$0")/.."
# local.env only sets defaults: non-empty values from the environment take precedence
if [ -f install/local.env ]; then _keep=$(export -p | grep -E '^declare -x KRAFT_[A-Z_]+="[^"]' || true); . install/local.env; eval "$_keep"; fi
T=$1; shift
I=${KRAFT_INSTANCE:-cua-kraft}
BD=${KRAFT_BASEDIR:-'C:\Tools'}
[[ $I =~ ^[a-z0-9][a-z0-9-]{0,39}$ ]] || { echo "KRAFT_INSTANCE invalid" >&2; exit 2; }
[[ $BD =~ ^[A-Za-z]:(\\[A-Za-z0-9_-]+)+$ ]] || { echo "KRAFT_BASEDIR invalid (e.g. C:\\Tools)" >&2; exit 2; }
W="$BD\\$I"; F="${W//\\//}"
K=(-o BatchMode=yes -o ConnectTimeout=20 -o LogLevel=ERROR "$@")
[ -n "${KRAFT_SSH_KEY:-}" ] && K=(-i "$KRAFT_SSH_KEY" -o IdentitiesOnly=yes "${K[@]}")
V=$(grep -o '<Version>[^<]*' agent/Kraft.csproj | cut -d'>' -f2)
Z=dist/cua-kraft-$V.zip
[ -f "$Z" ] && [ -f "dist/cua-kraft-$V.sha256" ] || { echo "deploy: missing package $Z or dist/cua-kraft-$V.sha256 (build first with install/build-remote.sh)" >&2; exit 2; }
S=$(cat dist/cua-kraft-$V.sha256)
enc() { python3 -c 'import base64,sys; print(base64.b64encode(sys.stdin.read().encode("utf-16-le")).decode())'; }
# Next steps for "Base folder unsafe: <path>: <account> <rights>; ...": nothing is changed automatically.
# Same ACL as install/safe-base.ps1 and CUSTOMIZING.md: owner Administrators, Administrators + SYSTEM full control,
# Users read/execute, inheritance off.
unsafe_help() {
  local msg=${1#Base folder unsafe: } item path seen=" "
  echo "deploy: the base folder check failed. Nothing was changed. Next steps (run as administrator on the target):"
  echo "  Option A: make the flagged folder admin-only. First check what else lives there, then back up the ACL:"
  while IFS= read -r item; do
    path=$(printf '%s' "$item" | sed -n 's/^\([A-Za-z]:\\[^:]*\): .*/\1/p')
    [ -n "$path" ] && [[ $seen != *" $path "* ]] || continue
    seen+="$path "
    if [[ $path =~ ^[A-Za-z]:\\?$ ]]; then
      echo "    $path is a drive root: do not change it, choose another base folder (option B)"; continue
    fi
    echo "    icacls $path /save %TEMP%\\kraft-acl-backup.txt /t     (restore: icacls <parent folder> /restore %TEMP%\\kraft-acl-backup.txt)"
    echo "    icacls $path /inheritance:r /grant:r *S-1-5-32-544:(OI)(CI)F *S-1-5-18:(OI)(CI)F *S-1-5-32-545:(OI)(CI)RX"
    echo "    icacls $path /setowner *S-1-5-32-544"
  done < <(printf '%s\n' "$msg" | sed 's/; /\n/g')
  echo "    (in PowerShell quote each *S-1-... argument; then run deploy again)"
  echo "  Option B: use another base folder that does not inherit rights from an open parent, e.g. KRAFT_BASEDIR='C:\\Tools'"
  echo "    (missing folders are created admin-only by the check). Details: CUSTOMIZING.md, Base folder safety."
}
# check or safely create the base folder first (install/safe-base.ps1, embedded without comments)
PREP="$(grep -v '^ *#' install/safe-base.ps1)"$'\n''Assert-SafeBase "'"$BD"'"
$r = "'"$W"'"; New-Item -ItemType Directory -Force $r | Out-Null
& icacls.exe $r /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-545:(OI)(CI)RX" /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw ("icacls failed (exit " + $LASTEXITCODE + ") on " + $r) }
& icacls.exe $r /setowner "*S-1-5-32-544" /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) { throw ("icacls setowner failed (exit " + $LASTEXITCODE + ") on " + $r) }
$u = Join-Path $r "upload"; if (Test-Path $u) { cmd /c rmdir /s /q $u }; New-Item -ItemType Directory -Force $u | Out-Null'
if ! PO=$(ssh "${K[@]}" "$T" "powershell -NoProfile -EncodedCommand $(printf '%s' "$PREP" | enc)" 2>&1); then
  if UNSAFE=$(printf '%s\n' "$PO" | tr -d '\r' | grep -o 'Base folder unsafe.*' | head -1) && [ -n "$UNSAFE" ]; then
    printf '%s\n' "$UNSAFE" >&2
    unsafe_help "$UNSAFE" >&2
  else
    printf '%s\n' "$PO" | tail -5 >&2
  fi
  echo "deploy: ERROR while preparing $W (see above; securing the base folder: CUSTOMIZING.md)" >&2; exit 1
fi
scp -q "${K[@]}" "$Z" "$T:$F/upload/package.zip"
# install.ps1 as a file instead of inline: with cmd as the default SSH shell the command line would be > 8191 characters
IS=$(sha256sum install/install.ps1 | cut -d' ' -f1)
scp -q "${K[@]}" install/install.ps1 "$T:$F/upload/install.ps1"
CMD="\$ProgressPreference = 'SilentlyContinue'
\$p = '$W\\upload\\install.ps1'
if ((Get-FileHash \$p -Algorithm SHA256).Hash -ne '${IS^^}') { Write-Output 'Installer hash mismatch'; exit 1 }
& \$p -Zip '$W\\upload\\package.zip' -Sha256 '$S' -Instance '$I' -BaseDir '$BD'"
OUT=$(ssh "${K[@]}" "$T" "powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand $(printf '%s' "$CMD" | enc)" 2>&1 | grep -v CLIXML | sed 's/<[^>]*>//g' || true)
printf "%s\n" "$OUT" > "${TMPDIR:-/tmp}/kraft-deploy-last.txt"; printf "%s\n" "$OUT" | grep -oE "(installed, package [0-9A-F]+|Installer hash mismatch|Swap failed.*|Hash mismatch.*|icacls failed.*|Installation aborted.*|Package without.*|Warning: task.*|Instance name invalid|Config instance.*|BaseDir invalid.*|Task $I-agent registered[^)]*\))" || true
if ! printf '%s' "$OUT" | grep -q "installed, package ${S^^}"; then echo "deploy: ERROR, no success line for package $S" >&2; exit 1; fi
ssh "${K[@]}" "$T" "cmd /c rmdir /s /q $W\\upload" >/dev/null || true
echo "Bridge command for hosts.json: cmd /c $W\\bin\\kraft.exe bridge"

#!/usr/bin/env bash
# Build on a Windows machine with the .NET 8 SDK and the C++ build tools (NativeAOT, win-x64): kraft.exe (bridge,
# console), kraftw.exe (agent, no window) and kraft-start.exe (starter), one native file each. Result:
# dist/cua-kraft-<version>.zip and .sha256 on the controller (the .sha256 comes from the build and is checked here).
#   install/build-remote.sh                  everything: upload, build (via SSH), fetch
#   install/build-remote.sh upload           only upload sources (then build on the build machine:
#                                            powershell -NoProfile -ExecutionPolicy Bypass -File <folder>\build.ps1)
#   install/build-remote.sh fetch <sha256>   only fetch; the SHA-256 from the build machine must match
# Settings (environment or install/local.env, see examples/local.env):
#   KRAFT_BUILD_HOST  user@host of the build machine (required)
#   KRAFT_BUILD_ROOT  working folder there, written with / (default C:/kraft-build)
#   KRAFT_BUILD_DIR   subfolder per build (default cua-kraft-build), so parallel builds do not overwrite each other
#   KRAFT_SSH_KEY     private key for ssh/scp (empty = ssh default)
set -euo pipefail
cd "$(dirname "$0")/.."
# local.env only sets defaults: non-empty values from the environment take precedence
if [ -f install/local.env ]; then _keep=$(export -p | grep -E '^declare -x KRAFT_[A-Z_]+="[^"]' || true); . install/local.env; eval "$_keep"; fi
H=${KRAFT_BUILD_HOST:?KRAFT_BUILD_HOST missing (user@host of the build machine, e.g. in install/local.env)}
K=(-o BatchMode=yes -o ConnectTimeout=20 -o LogLevel=ERROR)
[ -n "${KRAFT_SSH_KEY:-}" ] && K=(-i "$KRAFT_SSH_KEY" -o IdentitiesOnly=yes "${K[@]}")
B=${KRAFT_BUILD_DIR:-cua-kraft-build}
[[ $B =~ ^[a-z0-9][a-z0-9-]{0,39}$ ]] || { echo "KRAFT_BUILD_DIR invalid" >&2; exit 2; }
BR=${KRAFT_BUILD_ROOT:-C:/kraft-build}
[[ $BR =~ ^[A-Za-z]:(/[A-Za-z0-9_.-]+)+$ && ! $BR =~ /\.\.?(/|$) ]] || { echo "KRAFT_BUILD_ROOT invalid (e.g. C:/kraft-build)" >&2; exit 2; }
R="$BR/$B"
WR="${R//\//\\}"
V=$(grep -o '<Version>[^<]*' agent/Kraft.csproj | cut -d'>' -f2)
MODE=${1:-all}

upload() {
  ssh "${K[@]}" "$H" "powershell -NoProfile -Command \"Remove-Item -Recurse -Force $WR -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $WR\\agent\\w, $WR\\agent\\start, $WR\\agent\\ext, $WR\\install | Out-Null\""
  scp -q "${K[@]}" agent/*.cs agent/Kraft.csproj agent/app.manifest "$H:$R/agent/"
  scp -q "${K[@]}" agent/w/KraftW.csproj "$H:$R/agent/w/"
  scp -q "${K[@]}" agent/start/Start.cs agent/start/KraftStart.csproj "$H:$R/agent/start/"
  # extensions including subfolders (CUSTOMIZING.md allows one subfolder per feature)
  if [ -n "$(find agent/ext -name '*.cs' 2>/dev/null | head -1)" ]; then scp -rq "${K[@]}" agent/ext "$H:$R/agent/"; fi   # non-.cs files there are not compiled
  scp -q "${K[@]}" install/build.ps1 "$H:$R/build.ps1"
  scp -q "${K[@]}" install/install-local.ps1 install/install.ps1 install/safe-base.ps1 "$H:$R/install/"
  scp -q "${K[@]}" LICENSE THIRD-PARTY-NOTICES.txt "$H:$R/"
  echo "uploaded to $WR (version $V), source SHA-256 $( { cat agent/*.cs; find agent/ext -name '*.cs' -print0 2>/dev/null | LC_ALL=C sort -z | xargs -0 -r cat; cat agent/*.csproj agent/w/*.csproj agent/start/*.cs agent/start/*.csproj agent/app.manifest; } 2>/dev/null | sha256sum | cut -d' ' -f1)"
}

fetch() {
  mkdir -p dist
  scp -q "${K[@]}" "$H:$R/cua-kraft.zip" "dist/cua-kraft-$V.zip"
  local built; built=$(ssh "${K[@]}" "$H" "type $WR\\cua-kraft.zip.sha256" | tr -d '\r' | cut -d' ' -f1 || true)
  sha256sum "dist/cua-kraft-$V.zip" | cut -d' ' -f1 > "dist/cua-kraft-$V.sha256"
  if [ "$built" != "$(cat dist/cua-kraft-$V.sha256)" ]; then
    echo "SHA-256 mismatch: build ${built:-missing}, here $(cat dist/cua-kraft-$V.sha256)" >&2; rm -f "dist/cua-kraft-$V.zip" "dist/cua-kraft-$V.sha256"; exit 1
  fi
  if [ -n "${1:-}" ] && [ "$(tr 'A-F' 'a-f' <<<"$1")" != "$(cat dist/cua-kraft-$V.sha256)" ]; then
    echo "SHA-256 mismatch: build machine $1, here $(cat dist/cua-kraft-$V.sha256)" >&2; rm -f "dist/cua-kraft-$V.zip" "dist/cua-kraft-$V.sha256"; exit 1
  fi
  echo "dist/cua-kraft-$V.zip $(cat dist/cua-kraft-$V.sha256)"
}

case "$MODE" in
  upload) upload ;;
  fetch) fetch "${2:-}" ;;
  all)
    upload
    ssh "${K[@]}" "$H" "powershell -NoProfile -ExecutionPolicy Bypass -File $WR\\build.ps1" | tail -3
    fetch ;;
  *) echo "usage: $0 [upload|fetch <sha256>]" >&2; exit 2 ;;
esac

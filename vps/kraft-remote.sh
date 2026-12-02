#!/usr/bin/env bash
# MCP bridge (stdio) to cua-kraft on a Windows machine, for MCP clients (e.g. as the "command" of an MCP server).
# Usage: kraft-remote.sh <host>   (hosts from hosts.json, see kraft-call.py hosts); stderr: <log_dir>/kraft-remote-<host>.log
set -euo pipefail
[ -n "${1:-}" ] || { echo "usage: $0 <host>" >&2; exit 2; }
exec python3 "$(dirname "$(readlink -f "$0")")/kraft-call.py" mcp "$1"

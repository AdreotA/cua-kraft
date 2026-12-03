#!/usr/bin/env bash
# Install the public repo guard (ci/pre-push) into this clone and all its worktrees.
# Usage: ci/install-pre-push.sh            (run inside any worktree of the clone; run again after the hook changes)
# The hook and privacy_check.py are copied to ~/.config/cua-kraft/hooks/ so that a checked-out branch cannot change
# the checks that guard its own push. The private pattern list must exist at ~/.config/cua-kraft/private-patterns.txt
# (never in the repository); without it every push to the public repository is refused.
set -euo pipefail
src="$(cd "$(dirname "$0")" && pwd)"
dst="$HOME/.config/cua-kraft/hooks"
hooks="$(git rev-parse --path-format=absolute --git-common-dir)/hooks"
[ -z "$(git config core.hooksPath || true)" ] || { echo "core.hooksPath is set; install the hook there by hand" >&2; exit 1; }
if [ -e "$hooks/pre-push" ] && ! grep -q 'cua-kraft/hooks/pre-push' "$hooks/pre-push"; then
  echo "$hooks/pre-push exists and is not this guard; merge them by hand" >&2; exit 1
fi
mkdir -p "$dst"; chmod 700 "$HOME/.config/cua-kraft"
install -m 0755 "$src/pre-push" "$dst/pre-push"
install -m 0644 "$src/privacy_check.py" "$dst/privacy_check.py"
# privacy_check.py looks for the reviewed binaries next to itself
install -m 0644 "$src/binary-allowlist.txt" "$dst/binary-allowlist.txt"
printf '#!/bin/sh\nexec python3 "$HOME/.config/cua-kraft/hooks/pre-push" "$@"\n' > "$hooks/pre-push"
chmod 0755 "$hooks/pre-push"
[ -f "$HOME/.config/cua-kraft/private-patterns.txt" ] || echo "WARNING: ~/.config/cua-kraft/private-patterns.txt missing; pushes to the public repository will be refused" >&2
command -v gitleaks >/dev/null || echo "WARNING: gitleaks missing; pushes to the public repository will be refused" >&2
echo "installed: $hooks/pre-push -> $dst/pre-push"

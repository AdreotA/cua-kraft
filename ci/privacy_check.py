#!/usr/bin/env python3
"""Privacy check for the public repository: nothing private may reach it.

Used by the CI job "privacy check" (.github/workflows/privacy.yml) and by the local pre-push hook (ci/pre-push).
It checks added lines of a diff, the files of a tree, commit messages, author/committer names and mails, ref names
and free texts (PR title and body) against two rule sets:

  G<n>  generic rules, defined below (private IPv4 ranges, *.ts.net, personal paths, mail addresses, binary files)
  P<n>  private patterns: one Python regex per line (case-insensitive, '#' starts a comment line), read from
        --patterns FILE or from the environment variable PRIVATE_PATTERNS. The list itself is never part of the
        repository, because it would reveal the very terms it protects.

A finding is reported only as location plus rule number (file:line, commit id, "branch name", "PR title"); the
matched text and the pattern are never printed, so CI logs stay clean even when they are public.

Exit codes: 0 clean, 1 findings, 2 usage or setup error (e.g. private patterns required but missing).

Examples:
  privacy_check.py --range BASE..HEAD --tree HEAD --ref feat/x --require-private --patterns ~/.config/cua-kraft/private-patterns.txt
  PR_TITLE=... privacy_check.py --range BASE..HEAD --text-env PR_TITLE --require-private      (CI, list from env)
"""
import argparse
import ipaddress
import os
import re
import subprocess
import sys

NOREPLY = re.compile(r"^[\w.+-]+@users\.noreply\.github\.com$", re.I)
ALLOWED_MAIL = re.compile(
    r"^([\w.+-]+@users\.noreply\.github\.com|noreply@github\.com|git@github\.com|noreply@anthropic\.com|[\w.+-]+@example\.(com|org|net))$",
    re.I)
MAIL = re.compile(r"[\w.+-]+@[\w-]+(\.[\w-]+)*\.[A-Za-z]{2,}\b")  # user@<ip> (ssh target) is no mail
IPV4 = re.compile(r"(?<![\w.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\w.]*\d)")
# RFC 1918 and carrier-grade NAT (Tailscale), written as (first octet, second octet, prefix)
PRIVATE_NETS = [ipaddress.ip_network(f"{a}.{b}.0.0/{p}") for a, b, p in ((10, 0, 8), (172, 16, 12), (192, 168, 16), (100, 64, 10))]

# Generic rules on text. Placeholders like C:\Users\<name>, %USERNAME%, $USER, /home/user stay allowed.
GENERIC = [
    ("G2", re.compile(r"[\w-]+\.ts\.net\b", re.I)),                       # Tailscale tailnet names
    ("G3", re.compile(r"[A-Za-z]:[\\/]+Users[\\/]+(?![<%$]|\{|Public\b|Default\b|All Users\b|user(name)?\b|name\b|me\b|you\b|runneradmin\b)[\w.-]+", re.I)),
    ("G4", re.compile(r"(?<![\w.])/home/(?![<$]|\{|user\b|runner\b|name\b|me\b|you\b)[\w.-]+")),
]


def private_ips(line):
    for m in IPV4.finditer(line):
        try:
            ip = ipaddress.ip_address(".".join(m.groups()))
        except ValueError:
            continue
        if any(ip in n for n in PRIVATE_NETS):
            yield m


def text_rules(line, private):
    """Rule ids that hit this line (each at most once)."""
    hits = []
    if any(True for _ in private_ips(line)):
        hits.append("G1")
    for rid, rx in GENERIC:
        if rx.search(line):
            hits.append(rid)
    if any(not ALLOWED_MAIL.match(m.group(0)) for m in MAIL.finditer(line)):
        hits.append("G5")
    for rid, rx in private:
        if rx.search(line):
            hits.append(rid)
    return hits


def load_private(path, required):
    raw = None
    if path:
        p = os.path.expanduser(path)
        if os.path.isfile(p):
            with open(p, encoding="utf-8") as f:
                raw = f.read()
    if raw is None:
        raw = os.environ.get("PRIVATE_PATTERNS") or None
    if raw is None:
        if required:
            print("privacy check: SETUP ERROR, private pattern list not available "
                  "(file missing or secret PRIVATE_PATTERNS empty, e.g. PR from a fork)", file=sys.stderr)
            sys.exit(2)
        return []
    rules = []
    for n, line in enumerate(raw.splitlines(), 1):
        s = line.strip()
        if not s or s.startswith("#"):
            continue
        try:
            rules.append((f"P{n}", re.compile(s, re.I)))
        except re.error:
            print(f"privacy check: SETUP ERROR, private pattern on line {n} is not a valid regex", file=sys.stderr)
            sys.exit(2)
    if required and not rules:
        print("privacy check: SETUP ERROR, private pattern list is empty", file=sys.stderr)
        sys.exit(2)
    return rules


def git(*args, binary=False):
    r = subprocess.run(["git", *args], capture_output=True)
    if r.returncode != 0:
        print(f"privacy check: SETUP ERROR, git {args[0]} failed (exit {r.returncode})", file=sys.stderr)
        sys.exit(2)
    return r.stdout if binary else r.stdout.decode("utf-8", "replace")


def load_binary_allowlist():
    """Blob ids of binary files that a maintainer reviewed (ci/binary-allowlist.txt: '<blob id> <path>')."""
    ok = set()
    p = os.path.join(os.path.dirname(os.path.abspath(__file__)), "binary-allowlist.txt")
    if os.path.isfile(p):
        with open(p, encoding="utf-8") as f:
            for line in f:
                if line.strip() and not line.startswith("#"):
                    ok.add(line.split()[0])
    return ok


class Report:
    def __init__(self):
        self.findings = []

    def add(self, where, rules):
        for r in rules:
            self.findings.append(f"rule {r} at {where}")


def check_lines(rep, where_fmt, text, private):
    for i, line in enumerate(text.splitlines(), 1):
        hits = text_rules(line, private)
        if hits:
            rep.add(where_fmt(i), hits)


def check_blob(rep, path, data, private):
    if b"\0" in data[:8000]:
        # binary: scan printable runs for the text rules (metadata, embedded strings)
        text = data.decode("latin-1")
        hits = sorted(set(h for line in re.findall(r"[\x20-\x7e]{6,}", text) for h in text_rules(line, private)))
        if hits:
            rep.add(f"{path} (binary content)", hits)
        return
    check_lines(rep, lambda i: f"{path}:{i}", data.decode("utf-8", "replace"), private)


def check_diff(rep, base, head, private, allow_bin):
    # file names (added/renamed paths)
    for path in git("diff", "--name-only", "--no-renames", "--diff-filter=AMR", base, head).splitlines():
        hits = text_rules(path, private)
        if hits:
            rep.add(f"file name {path}", hits)
    # binary files need a reviewed entry in ci/binary-allowlist.txt
    for line in git("diff", "--numstat", "--no-renames", "--diff-filter=AM", base, head).splitlines():
        a, d, path = line.split("\t", 2)
        if a == "-" and d == "-":
            blob = git("rev-parse", f"{head}:{path}").strip()
            if blob not in allow_bin:
                rep.add(f"{path} (binary file not in ci/binary-allowlist.txt)", ["G7"])
            check_blob(rep, path, git("cat-file", "blob", blob, binary=True), private)
    # added lines with their new line numbers
    path, ln = None, 0
    for line in git("diff", "-U0", "--no-color", "--no-ext-diff", "--no-renames", base, head).splitlines():
        if line.startswith("+++ "):
            path = line[6:] if line.startswith("+++ b/") else None
        elif line.startswith("@@"):
            m = re.search(r"\+(\d+)", line)
            ln = int(m.group(1)) if m else 0
        elif line.startswith("+") and path:
            hits = text_rules(line[1:], private)
            if hits:
                rep.add(f"{path}:{ln}", hits)
            ln += 1


def check_tree(rep, rev, private):
    for path in git("ls-tree", "-r", "--name-only", rev).splitlines():
        hits = text_rules(path, private)
        if hits:
            rep.add(f"file name {path}", hits)
        check_blob(rep, path, git("cat-file", "blob", f"{rev}:{path}", binary=True), private)


def check_commits(rep, rng, private):
    for sha in git("rev-list", rng).split():
        short = sha[:10]
        an, ae, cn, ce = git("log", "-1", "--format=%an%x00%ae%x00%cn%x00%ce", sha).strip("\n").split("\0")
        for who, mail in (("author", ae), ("committer", ce)):
            if not (NOREPLY.match(mail) or mail.lower() == "noreply@github.com"):
                rep.add(f"commit {short} {who} mail", ["G6"])
        for who, name in (("author", an), ("committer", cn)):
            hits = text_rules(name, private)
            if hits:
                rep.add(f"commit {short} {who} name", hits)
        check_lines(rep, lambda i: f"commit {short} message line {i}", git("log", "-1", "--format=%B", sha), private)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--range", help="BASE..HEAD: added lines of the diff BASE...HEAD and all commits BASE..HEAD")
    ap.add_argument("--tree", help="check every file of this revision")
    ap.add_argument("--ref", action="append", default=[], help="branch or ref name to check (repeatable)")
    ap.add_argument("--text-env", action="append", default=[], help="name of an environment variable whose text is checked")
    ap.add_argument("--patterns", help="file with private patterns (else env PRIVATE_PATTERNS)")
    ap.add_argument("--require-private", action="store_true", help="fail (exit 2) without private patterns")
    a = ap.parse_args()

    private = load_private(a.patterns, a.require_private)
    rep = Report()
    if a.range:
        if ".." not in a.range or "..." in a.range:
            print("privacy check: SETUP ERROR, --range must be BASE..HEAD", file=sys.stderr)
            sys.exit(2)
        base, head = a.range.split("..")
        mb = git("merge-base", base, head).strip()
        check_diff(rep, mb, head, private, load_binary_allowlist())
        check_commits(rep, a.range, private)
    if a.tree:
        check_tree(rep, a.tree, private)
    for ref in a.ref:
        hits = text_rules(ref, private)
        if hits:
            rep.add(f"ref name #{a.ref.index(ref) + 1}", hits)
    for var in a.text_env:
        check_lines(rep, lambda i, v=var: f"{v} line {i}", os.environ.get(var, ""), private)

    found = sorted(set(rep.findings))
    for f in found:
        print("privacy check: FINDING " + f, file=sys.stderr)
    print(f"privacy check: {len(found)} finding(s), {len(private)} private pattern(s) loaded", file=sys.stderr)
    sys.exit(1 if found else 0)


if __name__ == "__main__":
    main()

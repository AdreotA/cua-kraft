#!/usr/bin/env python3
"""Privacy check for the public repository: nothing private may reach it.

Used by the CI job "privacy check" (.github/workflows/privacy.yml) and by the local pre-push hook (ci/pre-push).
It checks added lines, file names and binary files of a diff, the files of a tree, commit messages, author/committer
names and mails, the root of the history, ref names and free texts (PR title and body) against two rule sets:

  G<n>  generic rules, defined below (private IP ranges, *.ts.net, personal paths, mail addresses, binary files,
        foreign history)
  P<n>  private patterns: one Python regex per line (case-insensitive, '#' starts a comment line), read from
        --patterns FILE or from the environment variable PRIVATE_PATTERNS. The list itself is never part of the
        repository, because it would reveal the very terms it protects.

A finding is reported only as location plus rule number (file:line, commit id, "ref name #1", "PR title"); the
matched text and the pattern are never printed. A file name that itself hits a rule is shown as "file <hash>", so
CI logs stay clean even when they are public.

Exit codes: 0 clean, 1 findings, 2 usage or setup error (e.g. private patterns required but missing).

Examples:
  privacy_check.py --range BASE..HEAD --tree HEAD --ref feat/x --require-private --patterns ~/.config/cua-kraft/private-patterns.txt
  privacy_check.py --range BASE..HEAD --tree HEAD --github-event --require-private      (CI, list from env)
"""
import argparse
import hashlib
import ipaddress
import json
import os
import re
import subprocess
import sys

NOREPLY = re.compile(r"^[\w.+-]+@users\.noreply\.github\.com$", re.I)
ALLOWED_MAIL = re.compile(
    r"^([\w.+-]+@users\.noreply\.github\.com|noreply@github\.com|git@github\.com|noreply@anthropic\.com|[\w.+-]+@example\.(com|org|net))$",
    re.I)
MAIL = re.compile(r"[\w.+-]+@[\w-]+(\.[\w-]+)*\.[A-Za-z]{2,}\b")  # user@<ip> (ssh target) is no mail
IPV4 = re.compile(r"(?<![\d.])(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})(?![\w.]*\d)")
# RFC 1918 and carrier-grade NAT (Tailscale), written as (first octet, second octet, prefix)
PRIVATE_NETS = [ipaddress.ip_network(f"{a}.{b}.0.0/{p}") for a, b, p in ((10, 0, 8), (172, 16, 12), (192, 168, 16), (100, 64, 10))]
TAILNET_V6 = re.compile(r"\bfd7a:115c:a1e0:", re.I)                     # Tailscale's IPv6 range

# Generic rules on text. Placeholders like C:\Users\<name>, %USERNAME%, $USER, /home/user stay allowed.
USER_OK = r"(?![<%$]|\{|Public\b|Default\b|All Users\b|user(name)?\b|name\b|me\b|you\b|runner(admin)?\b|Shared\b)"
GENERIC = [
    ("G2", re.compile(r"[\w-]+\.ts\.net\b", re.I)),                       # Tailscale tailnet names
    ("G3", re.compile(r"[A-Za-z]:[\\/]+Users[\\/]+" + USER_OK + r"[\w.-]+", re.I)),
    ("G4", re.compile(r"(?<![\w.])/(home|Users)/" + USER_OK + r"[\w.-]+")),
]


def private_ips(line):
    for m in IPV4.finditer(line):
        try:
            ip = ipaddress.ip_address(".".join(str(int(g)) for g in m.groups()))
        except ValueError:
            continue
        if any(ip in n for n in PRIVATE_NETS):
            yield m


def text_rules(line, private):
    """Rule ids that hit this line (each at most once)."""
    hits = []
    if any(True for _ in private_ips(line)) or TAILNET_V6.search(line):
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
            with open(p, encoding="utf-8-sig") as f:   # -sig: a BOM must not hide the first pattern
                raw = f.read()
    if raw is None:
        raw = os.environ.get("PRIVATE_PATTERNS") or None
    if raw is not None:
        raw = raw.lstrip("\ufeff")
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
    r = subprocess.run(["git", "-c", "core.quotePath=false", *args], capture_output=True)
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


class Checker:
    def __init__(self, private):
        self.private = private
        self.findings = set()

    def add(self, where, rules):
        for r in rules:
            self.findings.add(f"rule {r} at {where}")

    def label(self, path):
        """The path, or a hash of it when the path itself is not fit for a public log."""
        if text_rules(path, self.private):
            return "file " + hashlib.sha256(path.encode("utf-8")).hexdigest()[:10]
        return path

    def path_name(self, path):
        hits = text_rules(path, self.private)
        if hits:
            self.add(f"file name of {self.label(path)}", hits)

    def lines(self, where_fmt, text):
        for i, line in enumerate(text.splitlines(), 1):
            hits = text_rules(line, self.private)
            if hits:
                self.add(where_fmt(i), hits)

    def blob(self, path, data):
        if b"\0" in data[:8000]:
            # binary: scan printable runs (ASCII and UTF-16LE) for the text rules (metadata, embedded strings)
            runs = re.findall(rb"[\x20-\x7e]{6,}", data) + [m.replace(b"\0", b"") for m in re.findall(rb"(?:[\x20-\x7e]\0){6,}", data)]
            hits = sorted(set(h for r in runs for h in text_rules(r.decode("latin-1"), self.private)))
            if hits:
                self.add(f"{self.label(path)} (binary content)", hits)
            return
        if data[:2] in (b"\xff\xfe", b"\xfe\xff"):
            text = data.decode("utf-16", "replace")
        else:
            text = data.decode("utf-8", "replace")
        lab = self.label(path)
        self.lines(lambda i: f"{lab}:{i}", text)

    def diff(self, base, head, allow_bin):
        for path in filter(None, git("diff", "-z", "--name-only", "--no-renames", "--diff-filter=AMR", base, head).split("\0")):
            self.path_name(path)
            data = git("cat-file", "blob", f"{head}:{path}", binary=True)
            if b"\0" in data[:8000]:
                blob = git("rev-parse", f"{head}:{path}").strip()
                if blob not in allow_bin:
                    self.add(f"{self.label(path)} (binary file not in ci/binary-allowlist.txt)", ["G7"])
                self.blob(path, data)
            elif data[:2] in (b"\xff\xfe", b"\xfe\xff"):
                self.blob(path, data)               # UTF-16 text: git diff shows it as binary
        # added lines with their new line numbers; '+++ ' counts as file header only before the first hunk
        path, ln, header = None, 0, False
        for line in git("diff", "-U0", "--no-color", "--no-ext-diff", "--no-renames", "--no-textconv", "-a",
                        base, head).splitlines():
            if line.startswith("diff --git "):
                path, header = None, True
            elif header and line.startswith("+++ "):
                path = line[6:] if line.startswith("+++ b/") else None
            elif line.startswith("@@"):
                header = False
                m = re.search(r"\+(\d+)", line)
                ln = int(m.group(1)) if m else 0
            elif not header and line.startswith("+") and path:
                hits = text_rules(line[1:], self.private)
                if hits:
                    self.add(f"{self.label(path)}:{ln}", hits)
                ln += 1

    def tree(self, rev):
        for path in filter(None, git("ls-tree", "-r", "-z", "--name-only", rev).split("\0")):
            self.path_name(path)
            self.blob(path, git("cat-file", "blob", f"{rev}:{path}", binary=True))

    def root(self, rev, public_root):
        roots = git("rev-list", "--max-parents=0", rev).split()
        if roots != [public_root]:
            self.add(f"history of {rev[:10]} (does not start at the public root commit alone)", ["G8"])

    def commits(self, rng):
        for sha in git("rev-list", rng).split():
            short = sha[:10]
            an, ae, cn, ce = git("log", "-1", "--format=%an%x00%ae%x00%cn%x00%ce", sha).strip("\n").split("\0")
            for who, mail in (("author", ae), ("committer", ce)):
                if not (NOREPLY.match(mail) or mail.lower() == "noreply@github.com"):
                    self.add(f"commit {short} {who} mail", ["G6"])
            for who, name in (("author", an), ("committer", cn)):
                hits = text_rules(name, self.private)
                if hits:
                    self.add(f"commit {short} {who} name", hits)
            self.lines(lambda i: f"commit {short} message line {i}", git("log", "-1", "--format=%B", sha))


def github_event_texts():
    """PR title, body and head branch from $GITHUB_EVENT_PATH (read here, never passed through the job's env)."""
    p = os.environ.get("GITHUB_EVENT_PATH")
    if not p or not os.path.isfile(p):
        print("privacy check: SETUP ERROR, GITHUB_EVENT_PATH not available", file=sys.stderr)
        sys.exit(2)
    with open(p, encoding="utf-8") as f:
        ev = json.load(f)
    pr = ev.get("pull_request") or {}
    return [("PR title", pr.get("title") or ""), ("PR body", pr.get("body") or ""),
            ("PR branch name", (pr.get("head") or {}).get("ref") or "")]


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--range", help="BASE..HEAD: added lines of the diff BASE...HEAD and all commits BASE..HEAD")
    ap.add_argument("--tree", help="check every file of this revision")
    ap.add_argument("--public-root", help="the history of --tree (or HEAD of --range) must start at this commit alone")
    ap.add_argument("--ref", action="append", default=[], help="branch or ref name to check (repeatable)")
    ap.add_argument("--text-env", action="append", default=[], help="name of an environment variable whose text is checked")
    ap.add_argument("--github-event", action="store_true", help="check PR title, body and branch from $GITHUB_EVENT_PATH")
    ap.add_argument("--patterns", help="file with private patterns (else env PRIVATE_PATTERNS)")
    ap.add_argument("--require-private", action="store_true", help="fail (exit 2) without private patterns")
    a = ap.parse_args()

    c = Checker(load_private(a.patterns, a.require_private))
    head = a.tree
    if a.range:
        if ".." not in a.range or "..." in a.range:
            print("privacy check: SETUP ERROR, --range must be BASE..HEAD", file=sys.stderr)
            sys.exit(2)
        base, head = a.range.split("..")
        c.diff(git("merge-base", base, head).strip(), head, load_binary_allowlist())
        c.commits(a.range)
    if a.tree:
        c.tree(a.tree)
    if a.public_root:
        c.root(git("rev-parse", head or "HEAD").strip(), a.public_root)
    for n, ref in enumerate(a.ref, 1):
        hits = text_rules(ref, c.private)
        if hits:
            c.add(f"ref name #{n}", hits)
    texts = [(v, os.environ.get(v, "")) for v in a.text_env] + (github_event_texts() if a.github_event else [])
    for name, text in texts:
        c.lines(lambda i, n=name: f"{n} line {i}", text)

    for f in sorted(c.findings):
        print("privacy check: FINDING " + f, file=sys.stderr)
    print(f"privacy check: {len(c.findings)} finding(s), {len(c.private)} private pattern(s) loaded", file=sys.stderr)
    sys.exit(1 if c.findings else 0)


if __name__ == "__main__":
    main()

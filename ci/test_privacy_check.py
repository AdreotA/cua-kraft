#!/usr/bin/env python3
"""Tests for ci/privacy_check.py and ci/pre-push. Run: python3 ci/test_privacy_check.py

Uses a throw-away git repository and an artificial private term; the real private list is never needed here.
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import privacy_check as pc  # noqa: E402

TERM = "zeltrobix"              # artificial private term used only by these tests
PRIVATE = [("P1", __import__("re").compile(TERM, __import__("re").I))]
NOREPLY = "1+tester@users.noreply.github.com"
AT, DOT = "@", "."


def j(*parts):
    """Join parts at runtime, so this file itself contains no text that the checker would flag."""
    return "".join(parts)


BAD_MAIL = j("bob", AT, "mail", DOT, "test", DOT, "org")


class Rules(unittest.TestCase):
    def hits(self, s):
        return pc.text_rules(s, PRIVATE)

    def test_private_ip_ranges(self):
        for s in (j("10.1", ".2.3"), j("172.20", ".0.5"), j("192.168", ".1.9"), j("100.73", ".1.2")):
            self.assertIn("G1", self.hits(f"host {s} here"), s)
        for s in ("192.0.2.20", "127.0.0.1", "8.8.8.8", "1.0.0.0", "version 0.6.5", "100.200.1.1"):
            self.assertNotIn("G1", self.hits(s), s)

    def test_paths_tailnet_mail(self):
        self.assertIn("G2", self.hits(j("box.tail0000", DOT, "ts", DOT, "net")))
        self.assertIn("G3", self.hits(j("C:", "\\Users", "\\bob\\file.txt")))
        self.assertEqual([], self.hits(r"C:\Users\<name>\file.txt"))
        self.assertIn("G4", self.hits(j("/ho", "me/bob/x")))
        self.assertEqual([], self.hits("/home/user/x"))
        self.assertIn("G5", self.hits("mail me: " + BAD_MAIL))
        self.assertEqual([], self.hits(f"Co-Authored-By: x <{NOREPLY}>"))
        self.assertEqual([], self.hits("ssh admin@192.0.2.10"))

    def test_private_term_case_insensitive(self):
        self.assertEqual(["P1"], self.hits(f"see {TERM.upper()}"))

    def test_bom_does_not_hide_the_first_pattern(self):
        d = tempfile.mkdtemp()
        try:
            f = os.path.join(d, "p.txt")
            with open(f, "w", encoding="utf-8-sig") as fh:
                fh.write(TERM + "\nsecondterm\n")
            rules = pc.load_private(f, True)
            self.assertEqual(["P1"], pc.text_rules(f"see {TERM}", rules))
        finally:
            shutil.rmtree(d)


class Repo(unittest.TestCase):
    def setUp(self):
        self.d = tempfile.mkdtemp(prefix="privacy-test-", dir=HERE)
        self.env = dict(os.environ, GIT_AUTHOR_NAME="tester", GIT_COMMITTER_NAME="tester",
                        GIT_AUTHOR_EMAIL=NOREPLY, GIT_COMMITTER_EMAIL=NOREPLY,
                        GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1", PRIVATE_PATTERNS=TERM)
        self.git("init", "-q", "-b", "main")
        self.commit("README.md", "hello\n", "first")
        self.base = self.git("rev-parse", "HEAD")

    def tearDown(self):
        shutil.rmtree(self.d, ignore_errors=True)

    def git(self, *a):
        return subprocess.run(["git", *a], cwd=self.d, env=self.env, check=True, capture_output=True,
                              text=True).stdout.strip()

    def commit(self, path, text, msg, env=None):
        with open(os.path.join(self.d, path), "w") as f:
            f.write(text)
        self.git("add", path)
        e = dict(self.env, **(env or {}))
        subprocess.run(["git", "commit", "-q", "-m", msg], cwd=self.d, env=e, check=True)
        return self.git("rev-parse", "HEAD")

    def run_check(self, *args):
        r = subprocess.run([sys.executable, os.path.join(HERE, "privacy_check.py"), *args, "--require-private"],
                           cwd=self.d, env=self.env, capture_output=True, text=True)
        return r.returncode, r.stderr

    def test_clean_range_passes(self):
        head = self.commit("a.txt", "nothing to see\n", "docs: add a")
        self.assertEqual(0, self.run_check("--range", f"{self.base}..{head}", "--tree", head)[0])

    def test_findings_never_echo_the_match(self):
        head = self.commit("a.txt", f"line one\nsecret {TERM} here\n", f"fix: {TERM} in message")
        rc, err = self.run_check("--range", f"{self.base}..{head}", "--ref", f"feat/{TERM}")
        self.assertEqual(1, rc)
        self.assertIn("rule P1 at a.txt:2", err)
        self.assertIn("message line 1", err)
        self.assertIn("ref name #1", err)
        self.assertNotIn(TERM, err.lower())

    def test_author_mail_must_be_noreply(self):
        head = self.commit("a.txt", "x\n", "docs: x", env={"GIT_AUTHOR_EMAIL": BAD_MAIL})
        rc, err = self.run_check("--range", f"{self.base}..{head}")
        self.assertEqual(1, rc)
        self.assertIn("author mail", err)

    def test_committer_mail_must_be_noreply(self):
        head = self.commit("a.txt", "x\n", "docs: x", env={"GIT_COMMITTER_EMAIL": BAD_MAIL})
        rc, err = self.run_check("--range", f"{self.base}..{head}")
        self.assertEqual(1, rc)
        self.assertIn("committer mail", err)

    def test_file_name_hit_is_hashed(self):
        head = self.commit(f"{TERM}-notes.md", "harmless\n", "docs: notes")
        rc, err = self.run_check("--range", f"{self.base}..{head}", "--tree", head)
        self.assertEqual(1, rc)
        self.assertIn("file name of file ", err)
        self.assertNotIn(TERM, err.lower())

    def test_foreign_root_is_refused(self):
        self.git("checkout", "-q", "--orphan", "other")
        other = self.commit("b.txt", "x\n", "other root")
        self.git("checkout", "-q", "main")
        self.git("merge", "-q", "--allow-unrelated-histories", "-m", "join", other)
        rc, err = self.run_check("--tree", "HEAD", "--public-root", self.base)
        self.assertEqual(1, rc)
        self.assertIn("G8", err)
        self.assertEqual(0, self.run_check("--tree", self.base, "--public-root", self.base)[0])

    def test_pr_texts_from_event_file(self):
        ev = os.path.join(self.d, "event.json")
        with open(ev, "w") as f:
            json.dump({"pull_request": {"title": f"fix {TERM}", "body": "ok", "head": {"ref": f"feat/{TERM}"}}}, f)
        env = dict(self.env, GITHUB_EVENT_PATH=ev)
        r = subprocess.run([sys.executable, os.path.join(HERE, "privacy_check.py"), "--github-event", "--require-private"],
                           cwd=self.d, env=env, capture_output=True, text=True)
        self.assertEqual(1, r.returncode)
        self.assertIn("rule P1 at PR title line 1", r.stderr)
        self.assertIn("rule P1 at PR branch name line 1", r.stderr)
        self.assertNotIn(TERM, r.stderr.lower())

    def test_binary_needs_allowlist(self):
        with open(os.path.join(self.d, "x.bin"), "wb") as f:
            f.write(b"\0\1\2 plain")
        self.git("add", "x.bin")
        self.git("commit", "-q", "-m", "test: binary")
        rc, err = self.run_check("--range", f"{self.base}..HEAD")
        self.assertEqual(1, rc)
        self.assertIn("G7", err)

    def test_missing_private_list_is_a_setup_error(self):
        env = dict(self.env)
        env.pop("PRIVATE_PATTERNS")
        r = subprocess.run([sys.executable, os.path.join(HERE, "privacy_check.py"), "--tree", "HEAD",
                            "--require-private"], cwd=self.d, env=env, capture_output=True, text=True)
        self.assertEqual(2, r.returncode)


class Hook(unittest.TestCase):
    """ci/pre-push decisions that do not need gitleaks or the private list (H1, H3, H2, other remotes)."""

    def setUp(self):
        self.d = tempfile.mkdtemp(prefix="privacy-hook-", dir=HERE)
        self.env = dict(os.environ, GIT_AUTHOR_NAME="t", GIT_COMMITTER_NAME="t", GIT_AUTHOR_EMAIL=NOREPLY,
                        GIT_COMMITTER_EMAIL=NOREPLY, GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        subprocess.run(["git", "init", "-q"], cwd=self.d, env=self.env, check=True)
        subprocess.run(["git", "commit", "-q", "--allow-empty", "-m", "root"], cwd=self.d, env=self.env, check=True)
        self.sha = subprocess.run(["git", "rev-parse", "HEAD"], cwd=self.d, env=self.env, capture_output=True,
                                  text=True).stdout.strip()

    def tearDown(self):
        shutil.rmtree(self.d, ignore_errors=True)

    def hook(self, url, line):
        r = subprocess.run([sys.executable, os.path.join(HERE, "pre-push"), "kern", url], input=line + "\n",
                           cwd=self.d, env=self.env, capture_output=True, text=True)
        return r.returncode, r.stderr

    def test_other_remote_passes(self):
        self.assertEqual(0, self.hook("git@github.com:someone/other.git",
                                      f"refs/heads/main {self.sha} refs/heads/main {'0' * 40}")[0])

    def test_public_main_refused(self):
        rc, err = self.hook("git@github.com:AdreotA/cua-kraft.git",
                            f"refs/heads/main {self.sha} refs/heads/main {'0' * 40}")
        self.assertEqual(1, rc)
        self.assertIn("H1", err)

    def test_private_branch_refused(self):
        rc, err = self.hook("https://github.com/AdreotA/cua-kraft",
                            f"refs/heads/custom/x {self.sha} refs/heads/feat/x {'0' * 40}")
        self.assertEqual(1, rc)
        self.assertIn("H3", err)

    def test_mixed_history_refused(self):
        """A branch that joined the public root with a foreign history (merge) is refused too."""
        r = lambda *a: subprocess.run(["git", *a], cwd=self.d, env=self.env, check=True, capture_output=True,
                                      text=True).stdout.strip()
        r("checkout", "-q", "--orphan", "foreign")
        r("commit", "-q", "--allow-empty", "-m", "foreign root")
        foreign = r("rev-parse", "HEAD")
        r("checkout", "-q", "--detach", self.sha)
        r("merge", "-q", "--allow-unrelated-histories", "-m", "join", foreign)
        head = r("rev-parse", "HEAD")
        src = open(os.path.join(HERE, "pre-push")).read().replace(
            'PUBLIC_ROOT = "c8be7caebbd630c1d9ea40dd0be18f6f44371564"', f'PUBLIC_ROOT = "{self.sha}"')
        hook = os.path.join(self.d, "hook.py")
        with open(hook, "w") as f:
            f.write(src)
        p = subprocess.run([sys.executable, hook, "kern", "git@github.com:AdreotA/cua-kraft.git"],
                           input=f"refs/heads/feat/x {head} refs/heads/feat/x {'0' * 40}\n", cwd=self.d, env=self.env,
                           capture_output=True, text=True)
        self.assertEqual(1, p.returncode)
        self.assertIn("H2", p.stderr)

    def test_foreign_history_refused(self):
        rc, err = self.hook("git@github.com:AdreotA/cua-kraft.git",
                            f"refs/heads/feat/x {self.sha} refs/heads/feat/x {'0' * 40}")
        self.assertEqual(1, rc)
        self.assertIn("H2", err)


if __name__ == "__main__":
    unittest.main(verbosity=1)

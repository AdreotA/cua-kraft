# Contributing: parallel feature threads

Rules for several agents or people working on kraft at the same time. Goal: nobody touches another contributor's
files, `main` can be merged into a customization branch without conflicts at any time, and nothing private ever
reaches this public repository (see "Public repository guard").

## Branches and folders

| Branch | Content | Folder (worktree) |
|---|---|---|
| `main` | universal core, publishable | `../cua-kraft-main` |
| `feat/<feature>` | one feature, branched from `main` | `../cua-kraft-<feature>` |
| customization branch | lives in a **separate private repository**, takes `main` in and only adds its own files (hosts, configuration, reports); never pushed here | main folder `cua-kraft` |

```
git -C <main-folder> fetch origin
git -C <main-folder> worktree add ../cua-kraft-<feature> -b feat/<feature> main
```

`<feature>`: lowercase letters, digits and `-`, at most 30 characters (it also becomes the instance name, see below).

## Workflow per feature

1. Create worktree and branch as above. In the worktree, change only your own files (table "Extension points").
2. Copy local settings into the worktree, do not commit them (both are in `.gitignore`):
   `install/local.env` and your own `vps/hosts.json` with the test host of your instance.
3. Build with your own build folder: `KRAFT_BUILD_DIR=kraft-<feature> install/build-remote.sh`.
4. Test only in **your own test instance** on the test machine, never in the production instance:
   `KRAFT_INSTANCE=kraft-<feature> install/deploy.sh <user@testmachine>`. The instance has its own folder
   (`<base>\kraft-<feature>`), its own pipe (`\\.\pipe\kraft-<feature>`), its own task (`kraft-<feature>-agent`)
   and its own log. Its `config.json` needs `"instance": "kraft-<feature>"`; `install.ps1` creates it that way on
   first install. Test host in your own `vps/hosts.json`:
   `"<testhost>-<feature>": {"user": "..", "address": "..", "root": "<base>\\kraft-<feature>"}`.
5. Tests on the controller without a device: `python3 vps/test_kraft_call.py`.
6. Done: rebase the feature branch onto `main` (`git rebase main`; `main` keeps a linear history), build and test
   again, push and open a PR to `main` (see "Pull requests"). **Never merge it yourself.**
7. Clean up after the merge: remove the test instance on the test machine (unregister task `kraft-<feature>-agent`,
   delete the folder), `git worktree remove ../cua-kraft-<feature>`, delete the branch.

## Pull requests

We work like a development team: every change comes as a PR, nobody merges their own PR.

| PR | from | to | Label |
|---|---|---|---|
| Core feature | `feat/<feature>` | `main` | `core`, plus `security` if security-relevant |
| Customization | `custom/<name>` | customization branch | `customization` (plus `security` if needed) |

Branch names for customization PRs use their own prefix and must not start with the name of the customization branch
itself, because git cannot store a branch `x` next to `x/<name>`.

1. **Open:** `gh pr create --base main --head feat/<feature> --label core [--label security]`. The template
   (`.github/pull_request_template.md`) asks for what/why, tests with measurements, risks and security relevance.
2. **Review:** A separate review thread (not the author) reads diff and tests and posts its verdict as a PR
   comment. The first line is exactly `VERDICT: MERGE` or `VERDICT: CHANGES NEEDED`, followed by the reasoning.
   A GitHub "Approve" is not possible because all threads work under the same account.
3. **Merge** (only the review or integration thread, or a human): only if CI is green **and** the latest verdict
   comment reads `VERDICT: MERGE`. PRs with label `security` only after the repository owner has approved them in
   the PR (comment "approved"). Merge type: rebase only (`gh pr merge --rebase`; the repository allows nothing
   else, `main` requires a linear history). Every commit GitHub writes while merging carries the merging account's
   commit mail (author for squash, committer for rebase), so the merging account must have "Keep my email
   addresses private" switched on in its GitHub settings; otherwise the privacy check on `main` fails (rule G6).
4. **Pass on:** Afterwards merge `main` into the customization branch (in the main folder `git merge main`, push it
   to its private repository only). Never merge the customization branch into `main` or into a feature branch.
5. All PRs run CI, also documentation-only ones (the checks are required).

**Branch protection:** `main` is protected: changes only by PR, the CI checks "build and test (Windows)",
"python tests and gitleaks (Linux)" and "privacy check" are required, linear history, no force pushes or deletion,
also for admins.

**CI and costs:** `.github/workflows/ci.yml` runs on every PR and on pushes to `main` (pushes to `feat/**` run only
through their PR; the guard below allows only `feat/<name>` branches here anyway).
No schedule; a new run cancels the previous one on the same branch, time limit
15 min per job. Jobs: "unit tests (Windows)", "engine tests, … (Windows)" on three machines and "package and
installer (Windows)" side by side (on push the package is also kept as artifact `cua-kraft-<branch>-<sha>`; use it only from a run that is green as a
whole), "build and test (Windows)", which passes only if these all passed, and "python tests and gitleaks (Linux)" (gitleaks
with verified checksum, Python tests, plus `ci/extra-tests.sh` if a branch brings its own tests). Standard runners are free
for a public repository; in a private copy every job is billed in full minutes, Windows at a higher rate.

**Artifact storage:** The free tier has 500 MB for artifacts, a package is ~10 MB. Therefore packages are built only
on push (not on every PR) and kept for only 2 days. Anyone who needs a
package longer downloads it. If the storage is full, the upload fails: delete old artifacts under Actions →
Caches/Artifacts, do not buy more.

| Job | Duration (measured 2026-12-25, three runs) |
|---|---|
| unit tests (Windows) | 24 to 44 s |
| engine tests, three machines (Windows) | 65 to 88 s each |
| package and installer (Windows) | 74 to 103 s, decides the length of the run |
| python tests and gitleaks (Linux) | 15 to 23 s |
| **Whole run** | **94 to 113 s** (one Windows job for everything before: 182 to 240 s) |

In a private copy a run counts about 9 Windows and 2 Linux minutes. So: test locally, then push, not every intermediate
state on its own.

**For the repository owner (no developer knowledge needed):** A PR is a change proposal. On GitHub, open the PR under
"Pull requests": at the top is the description (what, why, tests, risks), under "Files changed" you see every changed
line (red removed, green added), at the bottom the comments with the review thread's verdict and a green check mark
or red cross for CI. To approve a PR with label `security`, write a comment "approved" (or "not approved, because
…"); the integration thread merges it afterwards.

## Extension points (who changes which file)

New functionality goes into **separate files**. A feature changes core files only if it is explicitly a core
feature (table below), and then only one such feature at a time.

| Kind | Location | Mechanism |
|---|---|---|
| New tool | `agent/ext/<Feature>.cs` | `IKraftTool` (`agent/Extensions.cs`), discovered at start-up |
| New `act` action | `agent/ext/<Feature>.cs` | `IActAction`; the core verifies the effect via `ActContext.Want` |
| Image processing (e.g. redaction) | `agent/ext/<Feature>.cs` | `ICaptureFilter`, runs before scaling and encoding, error = no image. Applies only to kraft's `screenshot`, not to images of forwarded cua tools (the feature must deny those or handle them itself) |
| Helpers for Uia, Capture, Wins, Native | `agent/ext/<Feature>.cs` | `static partial class Uia { ... }` instead of changing the core file |
| Tests of a feature | `tests/Kraft.Tests/<Feature>Tests.cs` (platform-independent parts) | own file, add the needed sources to the csproj via `Compile Include` |
| Settings and rules of a feature | own section in `config.json` or `config.d\*.json` | `Config.Sections("<section>")`, section name = feature |
| Examples and docs of a feature | `examples/config.d/<feature>.json`, section in `CUSTOMIZING.md` | one section per feature at the end |

Core files (`agent/Config.cs`, `Server.cs`, `Tools.cs`, `Uia*.cs`, `Capture.cs`, `Wins.cs`, `Native*.cs`,
`Upstream.cs`, `Extensions.cs`, `vps/kraft-call.py`, `install/*`): only in a feature intended for that, and with a
small diff. If a feature needs a new extension point, bring that alone into `main` first.

Not in the feature branch:
- **Version** (`<Version>` in both csproj files, `Server.Version`): only raised by whoever integrates into `main`.
- Hosts, IPs, user names, paths of a specific machine, allowlists of a specific machine, reports with real data:
  these belong in the customization branch.

## Public repository guard

This repository is public. Hosts, IPs, user names, personal paths, names of customers, companies or their
programs, and reports with real data never go into it: not into files, commit messages, branch names, PR titles or
PR texts. Three layers make sure of it:

1. **Private pattern list**, never in this repository (it would reveal the terms it protects): one regex per line in
   `~/.config/cua-kraft/private-patterns.txt` on every machine with a clone, and the same content as the Actions
   secret `PRIVATE_PATTERNS`. Keep both in sync (`gh secret set PRIVATE_PATTERNS < file`).
2. **pre-push hook** (`ci/pre-push`, install once per clone with `ci/install-pre-push.sh`): pushes to this
   repository only to `feat/<name>`, only commits that descend from the public root commit alone (no old or private
   history), and only when `ci/privacy_check.py` (generic rules plus the private list) and gitleaks find nothing in
   the diff, the commit messages, author/committer and the branch names. Author and committer mails must be
   `…@users.noreply.github.com`.
3. **CI job "privacy check"** (`.github/workflows/privacy.yml`, required): the same checks on every PR, plus the
   PR title and body, with the checker from the base branch. Logs name only location and rule number (`G<n>` generic,
   `P<n>` line of the private list), never the matched text. **Pull requests from forks always fail this check:**
   GitHub gives them no secrets, so the private list is missing (setup error). A maintainer reviews such a PR, pushes
   its commits to a `feat/<name>` branch of this repository and opens the PR from there.

Binary files (images, archives) need a reviewed entry `<blob id> <path>` in `ci/binary-allowlist.txt`
(`git rev-parse HEAD:<path>` gives the blob id).

**Core changes made in a customization branch** come here only as a cherry-pick or patch onto a new branch from
`main`, never as a merge (a merge would carry the private history along; the hook refuses it):

```
git switch -c feat/<name> <public-remote>/main
git cherry-pick <commit>          # or: git format-patch -1 <commit> --stdout | git am
git commit --amend --reset-author # noreply identity; rewrite the message in English without private details
# then push (the hook checks) and open a PR
```

## Checks before merging into `main`

- CI green (build, `tests/Kraft.Tests`, `python3 vps/test_kraft_call.py`, `python3 ci/test_privacy_check.py`,
  gitleaks, privacy check).
- Cleanliness: `gitleaks detect --no-banner --log-opts="main..feat/<feature>"` without findings, and no
  machine-specific details in the diff (`git diff main...feat/<feature>`).
- `git diff --name-only --diff-filter=MD main...<customization-branch> --` stays empty (the customization branch
  changes no core file).

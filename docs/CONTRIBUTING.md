# Contributing: parallel feature threads

Rules for several agents or people working on kraft at the same time. Goal: nobody touches another contributor's
files, and `main` can be merged into a customization branch without conflicts at any time.

## Branches and folders

| Branch | Content | Folder (worktree) |
|---|---|---|
| `main` | universal core, publishable | `../cua-kraft-main` |
| `feat/<feature>` | one feature, branched from `main` | `../cua-kraft-<feature>` |
| customization branch | based on `main`, only adds its own files (hosts, configuration, reports) | main folder `cua-kraft` |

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
6. Done: merge `main` into the feature branch (`git merge main`), build and test again, push and open a PR
   to `main` (see "Pull requests"). **Never merge it yourself.**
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
   the PR (comment "approved"). Merge type: merge commit (`gh pr merge --merge`), no squash, so the history of the
   feature branches is kept.
4. **Pass on:** Afterwards merge `main` into the customization branch (in the main folder `git merge main`, push).
   Never merge the customization branch into `main` or into a feature branch.
5. PRs that change only documentation (`**/*.md`, `docs/**`) do not trigger CI; the verdict is enough there.

**Branch protection:** For private repositories without GitHub Pro, branch protection and rulesets are not available
(`gh api repos/<repo>/branches/main/protection` and `…/rulesets` answer HTTP 403 "Upgrade to GitHub Pro").
The rules above are therefore a **convention**: no direct push to `main` or the customization branch except the
merge of `main` into the customization branch. Nothing paid is enabled.

**CI and costs:** `.github/workflows/ci.yml` runs on PRs and on pushes to the integration branches (`main`,
customization branch; pushes to `feat/**` and to `custom/**` run only
through their PR). So always name PR branches `feat/<name>` or `custom/<name>`, otherwise every
push costs a separate run.
Not on documentation-only changes, no schedule; a new run cancels the previous one on the same branch, time limit
15 min per job. Jobs: "build and test (Windows)" (restore, build, test in Release; on push also the package as
artifact `cua-kraft-<branch>-<sha>`) and "python tests and gitleaks (Linux)" (gitleaks with verified checksum,
Python tests, plus `ci/extra-tests.sh` if a branch brings its own tests). Windows minutes count double against the
2000 free minutes per month.

**Artifact storage:** The free tier has 500 MB for artifacts, a package is ~35 MB. Therefore packages are built only
on push (not on every PR) and kept for only 2 days; at about 7 pushes a day that is ~490 MB. Anyone who needs a
package longer downloads it. If the storage is full, the upload fails: delete old artifacts under Actions →
Caches/Artifacts, do not buy more.

| Job | Duration (measured 2026-10-29, PR #1) | billed |
|---|---|---|
| build and test (Windows) | 1:32 min with package (first run, empty cache; billing rounds each job up to full minutes), shorter in a PR without package | 2 min × 2 = 4 min |
| python tests and gitleaks (Linux) | 0:18 min | 1 min |
| **Total per run** | | **approx. 5 min** |

At approx. 5 minutes per run, the 2000 minutes last for about 400 runs per month. So: test locally, then push,
not every intermediate state on its own.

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

Core files (`agent/Config.cs`, `Server.cs`, `Tools.cs`, `Uia.cs`, `Capture.cs`, `Wins.cs`, `Native.cs`,
`Upstream.cs`, `Extensions.cs`, `vps/kraft-call.py`, `install/*`): only in a feature intended for that, and with a
small diff. If a feature needs a new extension point, bring that alone into `main` first.

Not in the feature branch:
- **Version** (`<Version>` in both csproj files, `Server.Version`): only raised by whoever integrates into `main`.
- Hosts, IPs, user names, paths of a specific machine, allowlists of a specific machine, reports with real data:
  these belong in the customization branch.

## Checks before merging into `main`

- CI green (build, `tests/Kraft.Tests`, `python3 vps/test_kraft_call.py`, gitleaks).
- Cleanliness: `gitleaks detect --no-banner --log-opts="main..feat/<feature>"` without findings, and no
  machine-specific details in the diff (`git diff main...feat/<feature>`).
- `git diff --name-only --diff-filter=MD main...<customization-branch> --` stays empty (the customization branch
  changes no core file).

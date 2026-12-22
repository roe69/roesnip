---
name: release
description: Ship RoeSnip - "release it", "cut a release", "push it", "open the pr", "the release failed", "patch notes", "self update", "download badges", "nuget lock file", "run a cve audit". The pull request to main, the release workflow, patch notes, checking the self-update, lock files and the dependency audit.
---
# release
Merging to `main` releases nothing: it only lets people build it. A release is a separate workflow run, only when the owner
asks. Runner and signing details that are not in the workflow files are in Claude memory on the owner's PC.

| What | Path |
|---|---|
| Release workflow (dispatch input `version`; builds, signs the three Windows exes on win-build, publishes) and PR Guard (alerts on PRs touching `.github/`, build files, helpers, hooks, keys; a `.csproj` diff of only `<Version>` lines is not flagged; the owner's own PRs - opened by roe69 from this repo, every commit linked to roe69 - get findings in the run summary only, no comment or @mention; the guard always runs main's copy, so a PR changing it is judged by the old one | `.github/workflows/release.yml`, `.github/workflows/pr-guard.yml` |
| Keeps files only on the newest 3 releases | `.github/workflows/prune-releases.yml` |
| Avalonia install/self-update per OS (asset names must match release.yml) | `src/RoeSnip.App/AppShell/UpdateManager.cs`, `src/RoeSnip.Core/Updates/UpdateAssetNames.cs` |

## Ship
- Always push finished work: a branch and a PR (a direct push to `main` is refused), then `gh pr merge --merge --delete-branch`.
  The pre-push hook builds the tree. A change under `.github/`, `.githooks/`, build files or `helpers/` gets PR Guard findings.
- Get the release commit onto `main`, then release: `gh workflow run release.yml -R roe69/roesnip -f version=X.Y.Z` (next minor/patch after the latest release tag), watch it to completion, then `%LOCALAPPDATA%\RoeSnip\RoeSnip.exe --self-update-now`. An unreleased local swap is overwritten by the next release. Rule: never release (or merge a release PR) until the fix is proven on the owner's real desktop - by your own end-to-end check of the exact symptom, or the owner confirming the dev build works. A fix that needs a relog, a real key press or anything you could only test in isolation: give the owner the dev build path and what to try (they run it themselves), and ask before releasing. The workflow pushes no bump commit (main requires a PR, no bypass): bump `<Version>` in BOTH `src/RoeSnip/RoeSnip.csproj` and `src/RoeSnip.App/RoeSnip.App.csproj` on a branch, open a PR, merge it (0 approvals required), and confirm the merge landed (`git ls-remote origin main` shows the merge commit) before dispatching - prep rejects a version mismatch, and the version must exceed every published release. A direct push to `main` is refused (ruleset). Linux: push from a clean `git worktree` (the pre-push hook builds the working tree, not the pushed commits).
- Rule (NuGet): every restore in release.yml is `-p:RestoreLockedMode=true` against committed `packages.lock.json` and `packages.<rid>.lock.json` per project (`Directory.Build.props` picks the file by RuntimeIdentifier; the per-OS references make each RID's graph differ). Changing a package or `RuntimeIdentifiers` means regenerating them: commands in CONTRIBUTING.md "NuGet lock files". Trap: a MISSING lock file does not fail locked mode (restore writes a new one, rc 0; a changed hash fails NU1403), so both build legs assert the exact 29-file set is tracked and unchanged BEFORE the first restore (the list is inline in release.yml: update it when a project or RID is added) and have a "Restore left every lock file as committed" git-status step. NuGet caches are per run (NUGET_PACKAGES under RUNNER_TEMP, wiped at start and end); the release job accepts exactly the 14 asset names; pr-guard flags any runs-on that is not a plain ubuntu-/windows-/macos- image. A WPF publish needs `-r win-x64` or the pubxml's ILLink reference breaks the lock; `dotnet restore -r` is not the same as `publish -r` (it overrides RuntimeIdentifiers), use `dotnet msbuild -t:restore -p:RuntimeIdentifier=...`. "Run complete" is released: check `gh release view vX.Y.Z -R roe69/roesnip --json isDraft` is false, then `--self-update-now`. A red `sign-windows` = read its log; never sign by hand into a release.
- Rule: the session that releases writes the patch notes. Before dispatching, write `notes/vX.Y.Z.md` in a scratch directory from `git log --no-merges <last tag>..HEAD` (user-facing bullets, grouped Linux / macOS / Windows / All platforms when it helps, ASCII, no class/file names, skip `- ` internal commits and version-bump commits); after the run completes, `gh release edit vX.Y.Z -R roe69/roesnip --notes-file <file>` (release.yml leaves the body as the bare tag). The post-update toast links to that page.
- Linux resident: `setsid ~/.local/share/RoeSnip/RoeSnip.AppImage --self-update-now </dev/null >/dev/null 2>&1 &`, then grep the log for `--self-update-now: updated to X` (never pipe it: the relaunched resident holds the pipe and the command never returns). The resident only updates to a RELEASE - "my copy is old" after a main push means nothing was released. Linux background auto-update (same hourly `TrayApp.CheckForUpdatesAndAutoApplyAsync` as Windows) is tested by copying the previous release's `RoeSnip-linux-x64.AppImage` over the install, launching it plain, and expecting `auto-updating X -> Y...` then a relaunch within ~2 s.
- Verify the release build in the rig (`--auto state` answers, the new log lines appear); on the owner's resident only read its log after `--self-update-now` - never an `--automation` relaunch there.
- Rule (README badges): download badges come from GitHub releases only - "release dls" = shields `github/downloads/roe69/roesnip/total` (assets still published, so it drops when prune deletes files) and "latest dls" = `.../latest/total`; no total kept elsewhere (no stats branch, counter service or server). Labels go in `?label=` in the README URL (a changed URL also busts GitHub's cached image).

## CVE audit
- (audit `origin/main` in a `git archive` scratch copy): (1) NuGet:
  `dotnet restore RoeSnip.sln -p:EnableWindowsTargeting=true`, then per project `EnableWindowsTargeting=true dotnet
  list <proj> package --vulnerable --include-transitive` (the env var, or the Windows projects answer "Unable to read
  a package reference"; RoeSnip.App still fails - check every `packages*.lock.json` version against OSV's NuGet
  `querybatch` instead); (2) the bundled runtime: the app is self-contained, so the TFM's .NET line must be
  `active`/`maintenance` in `builds.dotnet.microsoft.com/dotnet/release-metadata/releases-index.json` and the build
  SDK its newest patch - Microsoft's advisories list supported lines only, so an EOL line counts as affected by
  every later runtime CVE; (3) pinned downloads in `release.yml` (appimagetool, Temurin JRE, jsign, libkmsp11) and
  `helpers/jxrenc/build.sh` (jxrlib commit; encoder only, fed our own TIFF).

## Keep this current
If you had to search for something this skill should have told you, or found a line here wrong, fix it in the same commit
as your change. One line per fact: paths, steps, traps - no history.

# RoeSnip

An HDR-correct snipping and screen-recording tray tool: the WPF app for Windows (`src/RoeSnip`) and the Avalonia app
for Windows, Linux and macOS (`src/RoeSnip.App`), sharing `src/RoeSnip.Core`. This repo is public and standalone: it
depends on no other checkout.

`README.md` is for the people who use it. `CONTRIBUTING.md` covers building, the project layout, the automation pipe,
lock files and commit titles.

## Playbooks (`.claude/skills/`)
| Request | Skill |
|---|---|
| Any change: overlay, annotations, loupe, toasts, capture, recording, sharing, logs, parity | `develop` |
| GNOME, Wayland, X11, KDE; testing in the isolated GNOME rig | `linux` |
| The WPF app: hooks, keyboard focus, latency, idle memory, sleep/resume, GIF encoder, theme | `windows` |
| Pull request, release, patch notes, self-update, lock files, CVE audit | `release` |
| The GitHub Pages site in `docs/`, the download button, README pictures | `website` |

If you had to search for something a playbook should have told you, or found a line in one wrong, fix it in the same
commit: one line per fact, no history. This repo is public: hosts, runner access and signing details go in Claude
memory on the PC, never in a tracked file.

## Rules
- Every feature or fix lands on every OS in the same session: WPF, Avalonia on Windows, Linux and macOS. Tick
  `docs/parity.md`.
- Never test on the desktop of the person at the PC, and never replace or stop their running copy: use the rig
  (`linux`) or the automation pipe.
- Never release a fix that was not proven on a real desktop: your own end-to-end check of the exact symptom, or the
  owner confirming a dev build.
- Smallest change that satisfies the request. Never claim "fixed" without evidence; say what was tested and what not.

## Commits
- One short, plain sentence saying what changed for the user; `Linux:` / `Windows:` when it is only there. Internal
  changes start with `- `.
- Commit finished work before the turn ends, by explicit path; never `git add -A`, never `--no-verify`.
- No AI credit lines. 7-bit ASCII everywhere; `.githooks/` checks both. Never rewrite pushed history.
- `main` takes pull requests only. Merging releases nothing.
